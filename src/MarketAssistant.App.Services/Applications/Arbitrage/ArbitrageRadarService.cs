using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 套利雷达后台服务：用户开启后每 5 分钟扫描一次，保存最近一次快照并经告警中心上报越过阈值的机会与稳定币脱锚，
/// 同时把越过阈值的资金费类机会记入雷达机会战绩（不依赖告警开关）。
/// 默认关闭，关闭时周期任务只读一次设置、不发任何网络请求。
/// </summary>
/// <remarks>
/// 告警按“边沿”触发：条件由不满足变为满足时上报一次，持续满足期间不重复；条件解除后再次满足才会重新上报。
/// 数据来源故障导致机会暂时从快照消失时，不视为条件解除，恢复后不会重复上报。
/// DI 单例是惰性创建的，必须在应用启动时显式解析一次才会开始周期扫描。
/// </remarks>
public sealed class ArbitrageRadarService : IDisposable
{
    public static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);

    /// <summary>启动后首次扫描的延迟：等告警中心与行情服务就绪，避免应用启动即打满外部接口。</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);

    private readonly IArbitrageRadarScanner _scanner;
    private readonly IUserSettingService _settingService;
    private readonly IAlertCenterService _alertCenter;
    private readonly RadarRecordService _recordService;
    private readonly ILogger<ArbitrageRadarService> _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly HashSet<string> _firingKeys = [];
    private readonly Task _loopTask;

    public ArbitrageRadarService(
        IArbitrageRadarScanner scanner,
        IUserSettingService settingService,
        IAlertCenterService alertCenter,
        RadarRecordService recordService,
        ILogger<ArbitrageRadarService> logger)
    {
        _scanner = scanner;
        _settingService = settingService;
        _alertCenter = alertCenter;
        _recordService = recordService;
        _logger = logger;

        _loopTask = Task.Run(() => BackgroundLoop.RunPeriodicAsync(
            "套利雷达扫描", StartupDelay, ScanInterval, ScanIfEnabledAsync, _logger, _cts.Token));
    }

    /// <summary>最近一次成功的扫描结果；尚未扫描过为 null。</summary>
    public RadarSnapshot? Latest { get; private set; }

    /// <summary>
    /// 用户是否开启了雷达。供只读的消费方（交易台的套利分析页）判断"现在该不该自己去扫"——
    /// <see cref="RefreshAsync"/> 是显式操作，不检查开关，页面不能拿它做首次加载。
    /// </summary>
    public bool IsEnabled => _settingService.CurrentSetting.ArbitrageRadar.Enabled;

    /// <summary>每次扫描完成后触发（在后台线程上），订阅方需自行切回 UI 线程。</summary>
    public event Action<RadarSnapshot>? SnapshotUpdated;

    /// <summary>
    /// 立即扫描一次并返回结果，不检查是否启用（调用方为用户在雷达页的显式操作）。
    /// 扫描失败向调用方抛出，不更新最近快照。
    /// </summary>
    public async Task<RadarSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken);
        try
        {
            var settings = _settingService.CurrentSetting.ArbitrageRadar.Clone();
            var snapshot = await _scanner.ScanAsync(settings, cancellationToken);

            Latest = snapshot;
            await RaiseAlertsAsync(snapshot, settings, cancellationToken);
            await RecordOpportunitiesAsync(snapshot, settings, cancellationToken);
            SnapshotUpdated?.Invoke(snapshot);
            return snapshot;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    internal async Task ScanIfEnabledAsync(CancellationToken cancellationToken)
    {
        if (!_settingService.CurrentSetting.ArbitrageRadar.Enabled)
            return;

        await RefreshAsync(cancellationToken);
    }

    private async Task RaiseAlertsAsync(RadarSnapshot snapshot, ArbitrageRadarSetting settings, CancellationToken cancellationToken)
    {
        if (!settings.AlertsEnabled)
        {
            _firingKeys.Clear();
            return;
        }

        var evaluated = BuildAlerts(snapshot, settings);
        var satisfiedKeys = evaluated.Where(item => item.Satisfied).Select(item => item.Alert.DedupeKey).ToHashSet();
        var evaluatedKeys = evaluated.Select(item => item.Alert.DedupeKey).ToHashSet();
        var allSourcesAvailable = snapshot.Sources.All(source => source.IsAvailable);

        // 条件解除：快照里仍有该项但不再满足；快照里没有该项只有在所有来源都正常时才算解除
        _firingKeys.RemoveWhere(key => !satisfiedKeys.Contains(key) && (allSourcesAvailable || evaluatedKeys.Contains(key)));

        foreach (var (alert, _) in evaluated.Where(item => item.Satisfied && !_firingKeys.Contains(item.Alert.DedupeKey)))
        {
            // 逐条隔离：一条上报失败不影响其余告警，也不记入已触发，下轮重试
            try
            {
                await _alertCenter.RaiseAlertAsync(alert, cancellationToken);
                _firingKeys.Add(alert.DedupeKey);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "套利雷达告警上报失败: {Title}", alert.Title);
            }
        }
    }

    /// <summary>
    /// 把越过阈值的资金费类机会记入雷达机会战绩，与告警同一条件，但不依赖告警开关。
    /// 记录是只读观察的旁路：写库失败只记日志，不影响扫描结果与告警，下次扫描会重试。
    /// </summary>
    private async Task RecordOpportunitiesAsync(RadarSnapshot snapshot, ArbitrageRadarSetting settings, CancellationToken cancellationToken)
    {
        var qualified = snapshot.Opportunities.Where(item => item.IsFunding && MeetsThreshold(item, settings)).ToList();
        if (qualified.Count == 0)
            return;

        try
        {
            await _recordService.RecordAsync(qualified, snapshot.UpdatedAt, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "雷达机会战绩记录失败，下次扫描重试");
        }
    }

    /// <summary>告警与战绩记录共用的条件：净值为正，且资金费类越过净年化阈值、CEX-DEX 越过净价差阈值。</summary>
    internal static bool MeetsThreshold(ArbitrageOpportunity item, ArbitrageRadarSetting settings) =>
        item.IsNetPositive
        && (item.Analysis.NetAnnualizedPercent is { } annualized
            ? annualized >= settings.MinNetAnnualizedPercent
            : item.Analysis.NetBps >= settings.MinCexDexNetBps);

    /// <summary>
    /// 把快照里每个机会与稳定币转成告警事件并标注当前是否满足上报条件。
    /// 机会是只读观察（Info，来源 Opportunity），脱锚是风险提示（Warning，来源 Risk）。
    /// </summary>
    internal static IReadOnlyList<(AlertEvent Alert, bool Satisfied)> BuildAlerts(RadarSnapshot snapshot, ArbitrageRadarSetting settings)
    {
        var alerts = new List<(AlertEvent, bool)>();

        foreach (var item in snapshot.Opportunities)
        {
            alerts.Add((new AlertEvent
            {
                MarketType = MarketType.Crypto,
                Symbol = item.Symbol + "USDT",
                Level = AlertLevel.Info,
                Source = AlertSource.Opportunity,
                Title = $"{item.KindText}：{item.Symbol}（{item.Structure}）",
                Content = $"{item.Summary}。{item.HeadlineText}（{item.SubHeadlineText}），{item.NotionalText}。" +
                          $"主要风险：{item.Analysis.Risks[0]}{item.SourcesText}。以上为粗估的只读观察，不构成交易建议，雷达不会下单。"
            }, MeetsThreshold(item, settings)));
        }

        foreach (var coin in snapshot.Stablecoins)
        {
            alerts.Add((new AlertEvent
            {
                MarketType = MarketType.Crypto,
                Symbol = coin.Symbol,
                Level = AlertLevel.Warning,
                Source = AlertSource.Risk,
                Title = $"稳定币脱锚：{coin.Symbol}",
                Content = $"{coin.Name} 价格 {coin.PriceText}，偏离 1 美元 {coin.DeviationText}（阈值 ±{settings.DepegThresholdPercent:0.##}%）；{coin.VenueText}；{coin.CirculatingText}。" +
                          "若你持有该稳定币，请关注赎回通道与流动性，不要把它当作等值的美元。"
            }, coin.IsDepegged));
        }

        return alerts;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loopTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "套利雷达服务停止异常（已忽略）");
        }

        _cts.Dispose();
        _scanLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
