using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading.Hedge;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 套利雷达页：展示最近一次扫描的机会与成本分解、稳定币锚定状态，并承载雷达自己的开关与估算设置。
/// 机会与估算与告警是交易台雷达页的两个分段，共用本 ViewModel。
/// 雷达默认关闭；开关与设置都立即写入用户设置，设置在下次扫描时生效。
/// 雷达只读观察，但资金费类机会带「对冲」入口：点击后由 <see cref="HedgeGroupService"/> 预检并弹出确认框，用户批准才会下单。
/// </summary>
public partial class ArbitrageRadarPageViewModel : ViewModelBase, IDisposable
{
    private readonly ArbitrageRadarService _radarService;
    private readonly IUserSettingService _settingService;
    private readonly HedgePlanner _hedgePlanner;
    private readonly HedgeGroupService _hedgeService;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;
    private readonly bool _isLoadingSettings = true;
    private bool _disposed;

    /// <summary>资金费类机会行：理论最优对在前，紧跟其后的可能是它的「可执行替代」。</summary>
    public ObservableCollection<ArbitrageOpportunityRow> FundingOpportunities { get; } = [];

    public ObservableCollection<ArbitrageOpportunity> CexDexOpportunities { get; } = [];

    public ObservableCollection<StablecoinStatus> Stablecoins { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowDisabledHint),
        nameof(ShowWaitingHint),
        nameof(ShowStaleHint),
        nameof(ShowParametersChangedHint))]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _alertsEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowDisabledHint),
        nameof(ShowWaitingHint),
        nameof(ShowStaleHint),
        nameof(HasHealthySources),
        nameof(ShowParametersChangedHint))]
    private bool _hasSnapshot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHealthySources))]
    private bool _hasDegradedSources;

    [ObservableProperty]
    private bool _hasFundingOpportunities;

    [ObservableProperty]
    private bool _hasCexDexOpportunities;

    [ObservableProperty]
    private bool _hasStablecoins;

    /// <summary>顶部来源条正文：数据来源、更新时间、覆盖范围；有来源不可用时改为降级说明。</summary>
    [ObservableProperty]
    private string _sourcesBannerText = string.Empty;

    /// <summary>机会分段顶部的一行：结果到达时的当前参数；之后改参数不会让它变（标记见 <see cref="ParametersChangedSinceScan"/>）。</summary>
    [ObservableProperty]
    private string _scanParametersText = string.Empty;

    /// <summary>
    /// 参数（含告警开关）在最近一次结果到达之后改过，改动要到下一次扫描才生效。
    /// 只在本实例内记录：离开交易台再回来时本 ViewModel 会重建，标记随之清零。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowParametersChangedHint))]
    private bool _parametersChangedSinceScan;

    [ObservableProperty]
    private decimal _capitalUsd;

    [ObservableProperty]
    private decimal _leverage;

    [ObservableProperty]
    private decimal _perpTakerFeeBps;

    [ObservableProperty]
    private decimal _spotTakerFeeBps;

    [ObservableProperty]
    private decimal _minNetAnnualizedPercent;

    [ObservableProperty]
    private decimal _minCexDexNetBps;

    [ObservableProperty]
    private decimal _depegThresholdPercent;

    /// <summary>雷达关闭且没有历史结果：说明默认关闭与开启后的行为。</summary>
    public bool ShowDisabledHint => !IsEnabled && !HasSnapshot;

    /// <summary>雷达已开启但首次扫描尚未完成。</summary>
    public bool ShowWaitingHint => IsEnabled && !HasSnapshot;

    /// <summary>雷达已关闭但仍展示关闭前的最后一次结果，提示它不会再更新。</summary>
    public bool ShowStaleHint => !IsEnabled && HasSnapshot;

    /// <summary>已有结果且所有数据来源本次都可用。</summary>
    public bool HasHealthySources => HasSnapshot && !HasDegradedSources;

    /// <summary>参数改过、展示的结果还是旧参数算的，且雷达在运行（下一次扫描确实会来）：提示并给出「立即扫描」。</summary>
    public bool ShowParametersChangedHint => ParametersChangedSinceScan && HasSnapshot && IsEnabled;

    public ArbitrageRadarPageViewModel(
        ArbitrageRadarService radarService,
        IUserSettingService settingService,
        HedgePlanner hedgePlanner,
        HedgeGroupService hedgeService,
        IDialogService dialogService,
        INotificationService notificationService,
        ILogger<ArbitrageRadarPageViewModel> logger)
        : base(logger)
    {
        _radarService = radarService;
        _settingService = settingService;
        _hedgePlanner = hedgePlanner;
        _hedgeService = hedgeService;
        _dialogService = dialogService;
        _notificationService = notificationService;

        var setting = settingService.CurrentSetting.ArbitrageRadar;
        IsEnabled = setting.Enabled;
        AlertsEnabled = setting.AlertsEnabled;
        CapitalUsd = setting.CapitalUsd;
        Leverage = setting.Leverage;
        PerpTakerFeeBps = setting.PerpTakerFeeBps;
        SpotTakerFeeBps = setting.SpotTakerFeeBps;
        MinNetAnnualizedPercent = setting.MinNetAnnualizedPercent;
        MinCexDexNetBps = setting.MinCexDexNetBps;
        DepegThresholdPercent = setting.DepegThresholdPercent;
        _isLoadingSettings = false;

        SetRetryCommand(ScanNowAsync);
        _radarService.SnapshotUpdated += OnSnapshotUpdated;
        if (_radarService.Latest is { } latest)
            Apply(latest);
    }

    /// <summary>开关：开启后立即扫描一次，关闭后后台循环不再发请求，已有结果保留展示。</summary>
    [RelayCommand]
    private async Task ToggleEnabledAsync()
    {
        var enable = !IsEnabled;
        _settingService.UpdateSetting(setting => setting.ArbitrageRadar.Enabled = enable);
        IsEnabled = enable;
        if (enable)
            await ScanNowAsync();
    }

    [RelayCommand]
    private void ToggleAlerts()
    {
        var enable = !AlertsEnabled;
        _settingService.UpdateSetting(setting => setting.ArbitrageRadar.AlertsEnabled = enable);
        AlertsEnabled = enable;
        ParametersChangedSinceScan = true;
    }

    /// <summary>立即扫描一次；结果经 SnapshotUpdated 回到 UI。</summary>
    [RelayCommand]
    private Task ScanNowAsync() => LoadAsync(async cancellationToken =>
    {
        await _radarService.RefreshAsync(cancellationToken);
        return true;
    }, "扫描套利雷达");

    partial void OnCapitalUsdChanged(decimal value) => Persist(setting => setting.CapitalUsd = value);

    partial void OnLeverageChanged(decimal value) => Persist(setting => setting.Leverage = value);

    partial void OnPerpTakerFeeBpsChanged(decimal value) => Persist(setting => setting.PerpTakerFeeBps = value);

    partial void OnSpotTakerFeeBpsChanged(decimal value) => Persist(setting => setting.SpotTakerFeeBps = value);

    partial void OnMinNetAnnualizedPercentChanged(decimal value) => Persist(setting => setting.MinNetAnnualizedPercent = value);

    partial void OnMinCexDexNetBpsChanged(decimal value) => Persist(setting => setting.MinCexDexNetBps = value);

    partial void OnDepegThresholdPercentChanged(decimal value) => Persist(setting => setting.DepegThresholdPercent = value);

    private void Persist(Action<ArbitrageRadarSetting> mutate)
    {
        if (_isLoadingSettings)
            return;

        _settingService.UpdateSetting(setting => mutate(setting.ArbitrageRadar));
        ParametersChangedSinceScan = true;
    }

    /// <summary>
    /// 资金费类的行：理论最优对按雷达排序在前，每条后面紧跟同币种同类型的可执行替代；
    /// 找不到对应理论行的替代（理论行因来源故障缺失）放在最后。
    /// </summary>
    private List<ArbitrageOpportunityRow> BuildFundingRows(RadarSnapshot snapshot)
    {
        var rows = new List<ArbitrageOpportunityRow>();
        var alternatives = snapshot.ExecutableAlternatives.ToList();
        foreach (var opportunity in snapshot.Opportunities.Where(item => item.IsFunding))
        {
            rows.Add(CreateRow(opportunity, isAlternative: false));
            foreach (var alternative in alternatives
                         .Where(item => item.Symbol == opportunity.Symbol && item.Kind == opportunity.Kind).ToList())
            {
                rows.Add(CreateRow(alternative, isAlternative: true));
                alternatives.Remove(alternative);
            }
        }

        rows.AddRange(alternatives.Select(item => CreateRow(item, isAlternative: true)));
        return rows;
    }

    private ArbitrageOpportunityRow CreateRow(ArbitrageOpportunity opportunity, bool isAlternative) =>
        new(opportunity, _hedgePlanner.Assess(opportunity, isAlternative), isAlternative, OpenHedgeAsync);

    /// <summary>
    /// 开对冲组：预检与确认框都在服务里完成。成功只提示一下；用户自己拒绝也只提示；预检拒绝与开仓失败（含已回滚）才弹出原因，
    /// 因为这些结果都意味着「钱没有按预期变成对冲仓位」，不能只闪一下通知。
    /// </summary>
    private Task OpenHedgeAsync(HedgeOption option) => SafeExecuteAsync(async () =>
    {
        var result = await _hedgeService.OpenAsync(option.Plan);
        if (result.Success)
        {
            _notificationService.ShowSuccess(result.Message);
            return;
        }

        if (result.UserDeclined)
        {
            _notificationService.ShowInfo(result.Message);
            return;
        }

        await _dialogService.ShowMessageAsync(result.Group is null ? "没有开对冲组" : "对冲开仓未完成", result.Message);
    }, "开对冲组");

    private void OnSnapshotUpdated(RadarSnapshot snapshot) =>
        Dispatcher.UIThread.Post(() => Apply(snapshot));

    private void Apply(RadarSnapshot snapshot)
    {
        if (_disposed)
            return;

        Replace(FundingOpportunities, BuildFundingRows(snapshot));
        Replace(CexDexOpportunities, snapshot.Opportunities.Where(item => !item.IsFunding));
        Replace(Stablecoins, snapshot.Stablecoins);
        HasFundingOpportunities = FundingOpportunities.Count > 0;
        HasCexDexOpportunities = CexDexOpportunities.Count > 0;
        HasStablecoins = Stablecoins.Count > 0;

        var unavailable = snapshot.Sources.Where(source => !source.IsAvailable).ToList();
        var available = string.Join("、", snapshot.Sources.Where(source => source.IsAvailable).Select(source => source.Name));
        var scope = $"更新于 {snapshot.UpdatedAt.ToLocalTime():HH:mm:ss}，覆盖 {snapshot.Symbols.Count} 个币种（自选 + 全市场候选池 + 主流币）";

        HasDegradedSources = unavailable.Count > 0;
        SourcesBannerText = HasDegradedSources
            ? $"部分数据来源本次不可用：{string.Join("；", unavailable.Select(source => $"{source.Name}（{source.Error}）"))}。" +
              $"涉及这些来源的机会可能缺失；可用来源：{available}。{scope}。"
            : $"数据来源：{available}。{scope}，开启期间每 {ArbitrageRadarService.ScanInterval.TotalMinutes:0} 分钟自动扫描一次。";
        ScanParametersText = $"当前结果按这组设置计算：本金 {CapitalUsd:N0} USD · 杠杆 {Leverage:0.##} 倍 · 吃单费率 永续 {PerpTakerFeeBps:0.##} / 现货 {SpotTakerFeeBps:0.##} bps";
        ParametersChangedSinceScan = false;
        HasSnapshot = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _radarService.SnapshotUpdated -= OnSnapshotUpdated;
        GC.SuppressFinalize(this);
    }
}
