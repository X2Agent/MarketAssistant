using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 单个交易环境的策略配置：策略列表、新建表单与该环境的风控设置。绑定一个固定环境的运行时，
/// 多个环境各有一个实例；在哪个环境的分组里创建，策略就属于哪个环境。
/// </summary>
public partial class StrategyConfigViewModel : ViewModelBase, IDisposable
{
    private readonly TradingStrategyService _strategyService;
    private readonly TradingDataService _dataService;
    private readonly MarketMonitor _marketMonitor;
    private readonly IDialogService _dialogService;
    private readonly CryptoPortfolioService _portfolioService;
    private readonly INotificationService _notificationService;
    private readonly TrackRecordService _trackRecordService;
    private readonly IExchangeClient _exchangeClient;
    private readonly IExchangeInstruments? _instruments;
    private readonly Func<bool> _isEnvironmentConfigured;
    private Task? _symbolsLoadTask;
    private bool _disposed;

    /// <summary>本页绑定的交易环境。</summary>
    public TradingEnvironment Environment { get; }

    /// <summary>新建表单头部标明的环境名：策略创建后只在这个环境运行，换环境要先切环境筛选条。</summary>
    public string EnvironmentDisplayName => TradingEnvironmentService.GetDisplayName(Environment);

    /// <summary>
    /// 策略列表标题下的口径说明：各场所的「当前价」含义不同（币安、OKX 是成交价，Hyperliquid 是买卖盘中间价），
    /// 触发条件按哪一种判断要让用户看见，而不是在后台强行对齐。
    /// </summary>
    public string PriceKindHint => $"触发条件按{_marketMonitor.PriceKind.GetDescription()}判断";

    public ObservableCollection<TradingStrategy> Strategies { get; } = [];

    /// <summary>
    /// AI 信号策略的影子战绩与实盘闸门预检（只读）。严格只读：只复用 TrackRecordService 的展示口径，
    /// 不改策略、风控与准入判定；读取失败只在策略区自己的位置提示，不让整页变成失败态。
    /// </summary>
    public ObservableCollection<AiStrategyRecordRow> AiStrategies { get; } = [];

    /// <summary>AI 影子战绩读取失败的原因；空串表示没有失败。读取失败不会被当成「还没有 AI 策略」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAiStrategyError))]
    private string _aiStrategyError = string.Empty;

    [ObservableProperty]
    private bool _hasAiStrategies;

    public bool HasAiStrategyError => AiStrategyError.Length > 0;

    // 风控配置
    [ObservableProperty] private RiskConfig _riskConfig = new();

    /// <summary>
    /// MarketMonitor（本环境的执行引擎）是否正在运行。策略的「运行中」就是引擎在执行它，没有单独的总开关：
    /// 启用 / 创建策略会拉起引擎，暂停或删除最后一条运行中的策略会停掉引擎。
    /// </summary>
    [ObservableProperty] private bool _isMonitorRunning;

    /// <summary>
    /// 标为「运行中」却没有被执行的策略数。引擎在应用重启后是关闭的，重启前运行中的策略不会自动恢复，
    /// 这个数大于 0 时策略区顶部出现「恢复运行 / 全部暂停」提示条；平时（引擎运行中，或没有运行中的策略）恒为 0。
    /// </summary>
    public int PendingResumeCount => IsMonitorRunning ? 0 : Strategies.Count(strategy => strategy.Status == StrategyStatus.Active);

    public bool HasPendingResume => PendingResumeCount > 0;

    public string PendingResumeMessage =>
        $"有 {PendingResumeCount} 条策略标记为运行中，但当前没有在运行，不会触发交易：应用重启后不会自动恢复，需要你确认。";

    partial void OnIsMonitorRunningChanged(bool value) => NotifyPendingResumeChanged();

    private void NotifyPendingResumeChanged()
    {
        OnPropertyChanged(nameof(PendingResumeCount));
        OnPropertyChanged(nameof(HasPendingResume));
        OnPropertyChanged(nameof(PendingResumeMessage));
    }

    public StrategyConfigViewModel(
        TradingVenueRuntime runtime,
        Func<bool> isEnvironmentConfigured,
        IDialogService dialogService,
        INotificationService notificationService,
        TrackRecordService trackRecordService,
        ILogger<StrategyConfigViewModel> logger)
        : base(logger)
    {
        Environment = runtime.Environment;
        _strategyService = runtime.Strategies;
        _dataService = runtime.DataService;
        _marketMonitor = runtime.Monitor;
        _dialogService = dialogService;
        _portfolioService = runtime.Portfolio;
        _notificationService = notificationService;
        _trackRecordService = trackRecordService;
        _exchangeClient = runtime.ExchangeClient;
        _instruments = runtime.ExchangeClient as IExchangeInstruments;
        _isEnvironmentConfigured = isEnvironmentConfigured;
        IsMonitorRunning = _marketMonitor.IsRunning;
        _marketMonitor.StatusChanged += OnMonitorStatusChanged;
        Strategies.CollectionChanged += (_, _) => NotifyPendingResumeChanged();
        ApplyScenarioPreset();
        SetRetryCommand(() => LoadStrategiesAsync());
        _symbolsLoadTask = LoadTradingSymbolsAsync();
        _ = LoadStrategiesAsync();
    }

    private void OnMonitorStatusChanged(bool isRunning)
    {
        // StatusChanged 由后台线程触发，需切回 UI 线程更新绑定属性
        Avalonia.Threading.Dispatcher.UIThread.Post(() => IsMonitorRunning = isRunning);
    }

    /// <summary>
    /// 首屏加载策略列表与风控配置。走 <see cref="ViewModelBase.LoadAsync"/> 以统一
    /// 加载/空/失败三态（骨架屏 + StateOverlayView），不再用 SafeExecuteAsync 静默失败。
    /// 空列表不算失败也不算"无数据页"：新建表单必须始终可操作，故空态由卡片内文案承担，
    /// 浮层只负责失败重试；失败时页面只显示浮层（列表与风控设置都未读到，
    /// 不能显示"暂无策略"，也不能开放保存），重试成功后恢复。
    /// </summary>
    private async Task LoadStrategiesAsync()
    {
        await LoadAsync(async _ =>
        {
            RiskConfig = await _dataService.LoadRiskConfigAsync();
            await RefreshStrategyListAsync();

            return true;
        }, "加载策略列表");
    }

    /// <summary>
    /// 重读策略列表与 AI 影子战绩：策略启停、新建与删除都会改变战绩口径，所以两者永远一起重读。
    /// </summary>
    private async Task RefreshStrategyListAsync()
    {
        var strategies = await _dataService.GetAllStrategiesAsync();
        Strategies.Clear();
        foreach (var strategy in strategies)
            Strategies.Add(strategy);

        await LoadAiStrategiesAsync();
    }

    /// <summary>
    /// 只重读策略列表：紧急停止会批量暂停策略，列表要跟着变。不走 <see cref="LoadStrategiesAsync"/>——
    /// 它连风险设置一起重读，会覆盖尚未保存的修改，也会让整块内容退回加载态。
    /// AI 影子战绩跟着列表一起重读：策略启停、新建与删除都会改变它的口径。
    /// </summary>
    [RelayCommand]
    private async Task ReloadStrategiesAsync()
    {
        await SafeExecuteAsync(RefreshStrategyListAsync, "刷新策略列表");
    }

    /// <summary>
    /// AI 策略影子战绩与闸门预检是策略区里的独立一块：这一块读取失败只在它自己的位置报错，
    /// 不让整块策略区变成失败态，也不与「还没有 AI 策略」混淆。
    /// </summary>
    private async Task LoadAiStrategiesAsync()
    {
        try
        {
            var records = await _trackRecordService.GetAiStrategyRecordsAsync(Environment);
            Replace(AiStrategies, records.Select(record => new AiStrategyRecordRow(record)));
            AiStrategyError = string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "加载 AI 策略影子战绩失败");
            AiStrategies.Clear();
            AiStrategyError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "读取 AI 策略影子战绩");
        }

        HasAiStrategies = AiStrategies.Count > 0;
    }

    [RelayCommand]
    private async Task ToggleStrategyAsync(TradingStrategy strategy)
    {
        await SafeExecuteAsync(async () =>
        {
            // 已完成或失败的策略不直接切换状态，避免误启动已结束的策略
            if (strategy.Status is StrategyStatus.Completed or StrategyStatus.Failed)
            {
                throw new FriendlyException($"策略当前状态为「{strategy.Status.GetDescription()}」，无法直接切换，请删除后重新创建");
            }

            var newStatus = strategy.Status == StrategyStatus.Active
                ? StrategyStatus.Paused
                : StrategyStatus.Active;

            // 能力闸门的第一道（第二道在 ExchangeConditionOrderService）：场所不支持追踪止损时不启动依赖它的策略，
            // 不能让用户以为交易所侧有追踪保护
            if (newStatus == StrategyStatus.Active && UsesTrailingStop(strategy) && !_exchangeClient.SupportsTrailingStop)
            {
                throw new FriendlyException(
                    $"{_exchangeClient.ExchangeName} 暂不支持交易所侧追踪止损，无法启动该策略；可删除后改用固定止盈止损重新创建");
            }

            // 启动策略 = 让引擎去执行它：先确保引擎在运行（实盘首次需确认），再标记为运行中。
            // 用户取消或引擎启动失败时策略状态保持不变
            if (newStatus == StrategyStatus.Active && !await EnsureMonitorRunningAsync(strategy))
                return;

            await _strategyService.UpdateStrategyStatusAsync(strategy.Id, newStatus);
            strategy.Status = newStatus;

            var index = Strategies.IndexOf(strategy);
            if (index >= 0)
            {
                Strategies.RemoveAt(index);
                Strategies.Insert(index, strategy);
            }

            if (newStatus == StrategyStatus.Paused)
                await StopMonitorWhenNoRunningStrategyAsync();

            // AI 影子战绩里每个策略的状态跟着启停变
            await LoadAiStrategiesAsync();
        }, "切换策略状态");
    }

    /// <summary>
    /// 让本环境的引擎运行起来；已在运行直接返回。引擎一启动，该环境所有运行中的策略会一起开始执行，
    /// 所以实盘环境下只要其中有会下真单的策略（非影子模式），启动前就要用户确认；测试网 / Demo 是虚拟资金，不确认。
    /// </summary>
    /// <param name="startingStrategy">正在启用 / 创建、尚未落库为运行中的策略；计入确认文案与「是否有真单策略」的判断。</param>
    /// <param name="confirmedByCaller">调用方（创建实盘策略）已经向用户确认过会用真实资金下单，这里不再重复确认。</param>
    /// <returns>false 表示用户取消，什么都没启动。</returns>
    /// <exception cref="FriendlyException">紧急停止期间引擎拒绝启动；其余启动失败（接入校验等）由引擎自己抛出。</exception>
    private async Task<bool> EnsureMonitorRunningAsync(TradingStrategy? startingStrategy = null, bool confirmedByCaller = false)
    {
        if (_marketMonitor.IsRunning)
            return true;

        var strategiesToRun = await _strategyService.GetStrategiesByStatusAsync(StrategyStatus.Active);
        if (startingStrategy is not null)
            strategiesToRun = [.. strategiesToRun, startingStrategy];

        if (!Environment.IsTestnet && !confirmedByCaller && strategiesToRun.Any(strategy => !IsShadowStrategy(strategy)))
        {
            var confirmed = await _dialogService.ShowConfirmationAsync(
                "在实盘环境启动策略",
                $"环境：{EnvironmentDisplayName}\n\n" +
                "这是实盘环境，订单会发送到真实账户。\n\n" +
                $"启动后，该环境运行中的 {strategiesToRun.Count} 条策略会在价格条件满足时自动下单。是否继续？",
                "启动策略",
                "取消",
                topmost: true,
                destructive: true);
            if (!confirmed)
                return false;
        }

        await _marketMonitor.StartAsync();

        // StartAsync 只有紧急停止期间才会不抛异常也不启动
        if (!_marketMonitor.IsRunning)
            throw new FriendlyException("交易处于紧急停止状态，策略无法启动。请先在状态条解除紧急停止。");

        return true;
    }

    /// <summary>
    /// 没有运行中的策略时停掉引擎：引擎只为运行中的策略存在，不留一个空转的后台监控。
    /// 以库里的运行中策略为准而不是本页列表：列表只是加载时的快照，AI 执行器会在后台随时新建运行中的追踪止损伴随策略，
    /// 只看列表会把引擎停在这些还在保护持仓的策略头上。
    /// </summary>
    private async Task StopMonitorWhenNoRunningStrategyAsync()
    {
        if (!_marketMonitor.IsRunning)
            return;

        var runningStrategies = await _strategyService.GetStrategiesByStatusAsync(StrategyStatus.Active);
        if (runningStrategies.Count == 0)
            await _marketMonitor.StopAsync();
    }

    /// <summary>恢复运行：应用重启后引擎是关闭的，标记为运行中的策略要用户确认后才开始执行（实盘会弹确认框）。</summary>
    [RelayCommand]
    private async Task ResumeRunningAsync()
    {
        await SafeExecuteAsync(async () => { await EnsureMonitorRunningAsync(); }, "恢复运行");
    }

    /// <summary>全部暂停：不恢复重启前运行中的策略。暂停是安全方向，不需要确认；暂停后没有运行中的策略就停掉引擎，不留空转的监控。</summary>
    [RelayCommand]
    private async Task PauseAllAsync()
    {
        await SafeExecuteAsync(async () =>
        {
            foreach (var strategy in await _strategyService.GetStrategiesByStatusAsync(StrategyStatus.Active))
                await _strategyService.UpdateStrategyStatusAsync(strategy.Id, StrategyStatus.Paused);

            await StopMonitorWhenNoRunningStrategyAsync();
            await RefreshStrategyListAsync();
        }, "全部暂停");
    }

    /// <summary>策略是否依赖追踪止损：追踪止损策略本身，或出场方式为追踪止损的 AI 策略。</summary>
    private static bool UsesTrailingStop(TradingStrategy strategy) => strategy.Type switch
    {
        StrategyType.TrailingStop => true,
        StrategyType.AISignal => AISignalParams.TryFromJson(strategy.CustomParams, out var parameters)
                                 && parameters?.ParsedExitStyle == ExitStyle.TrailingStop,
        _ => false
    };

    [RelayCommand]
    private async Task DeleteStrategyAsync(TradingStrategy strategy)
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
            "删除策略",
            $"确定删除策略「{strategy.Symbol} · {strategy.Type.GetDescription()}」吗？\n\n" +
            "删除后无法恢复，成交记录与持仓会保留。\n\n" +
            "它在交易所挂的止损 / 止盈条件单（如有）会被撤销，对应持仓将失去这层保护；" +
            "策略当前没有在运行时（如应用刚重启、尚未恢复运行），撤销推迟到下次恢复运行。",
            "删除",
            "取消",
            destructive: true);
        if (!confirmed)
            return;

        await SafeExecuteAsync(async () =>
        {
            await _strategyService.DeleteStrategyAsync(strategy.Id);
            Strategies.Remove(strategy);
            await StopMonitorWhenNoRunningStrategyAsync();
            await LoadAiStrategiesAsync();
        }, "删除策略");
    }

    [RelayCommand]
    private async Task ViewHistoryAsync(TradingStrategy strategy)
    {
        await SafeExecuteAsync(async () =>
        {
            var records = await _dataService.GetRecordsByStrategyAsync(strategy.Id);

            // 刷新策略最新状态（执行次数可能已被后台引擎更新）
            var latest = await _dataService.GetStrategyAsync(strategy.Id);
            if (latest != null)
            {
                strategy.ExecutionCount = latest.ExecutionCount;
                strategy.Status = latest.Status;
                strategy.LastTriggeredAt = latest.LastTriggeredAt;
            }

            // 通过对话框服务展示，避免 ViewModel 直接 new 窗口（便于测试与解耦）
            await _dialogService.ShowStrategyExecutionAsync(strategy, records);
        }, "查看策略执行历史");
    }

    /// <summary>风控配置保存成功后触发。交易监控的上限与变色阈值只在刷新时读风控，交易台据此刷新状态条。</summary>
    public event Action? RiskConfigSaved;

    [RelayCommand]
    private async Task SaveRiskConfigAsync()
    {
        // 与同页其它命令一致：保存失败必须可见，用户不能以为风控限额已生效；成功也要有反馈
        await SafeExecuteAsync(async () =>
        {
            await _dataService.SaveRiskConfigAsync(RiskConfig);
            _notificationService.ShowSuccess("风控设置已保存，下一笔订单起生效");
            RiskConfigSaved?.Invoke();
        }, "保存风控配置");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _marketMonitor.StatusChanged -= OnMonitorStatusChanged;
        GC.SuppressFinalize(this);
    }
}
