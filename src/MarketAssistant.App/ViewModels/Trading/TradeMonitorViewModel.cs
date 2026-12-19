using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;
using CommunityToolkit.Mvvm.Messaging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 单个交易环境的交易监控：状态条（运行状态、资金与风控占用、紧急停止）与持仓挂单。
/// 绑定一个固定环境的运行时，多个环境各有一个实例、互不影响。
/// 这里没有启停开关：策略是否在执行由策略分段里每条策略的启动 / 暂停决定（见 <see cref="StrategyConfigViewModel"/>）。
/// </summary>
public partial class TradeMonitorViewModel : ViewModelBase, IDisposable
{
    private const decimal RiskWarningThreshold = 0.8m;

    private readonly MarketMonitor _marketMonitor;
    private readonly CryptoPortfolioService _portfolioService;
    private readonly IExchangeClient _exchangeClient;
    private readonly TradingDataService _dataService;
    private readonly OrderStateSyncService _orderStateSyncService;
    private readonly EmergencyStopService _emergencyStopService;
    private readonly TradingHaltState _haltState;
    private readonly LiquidationRiskEvaluator _liquidationRiskEvaluator;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;

    public ObservableCollection<ExchangeOrderResult> OpenOrders { get; } = [];
    /// <summary>持仓快照：以交易所为准（含未实现盈亏、标记价、强平价、杠杆）。</summary>
    public ObservableCollection<PositionInfo> Positions { get; } = [];
    /// <summary>
    /// 需要关注的合约强平风险（接近 / 紧急级，仅合约模式有数据）。
    /// 安全级持仓不进列表：它们的强平价已在持仓行里展示，没有需要处理的事。
    /// </summary>
    public ObservableCollection<LiquidationRiskInfo> LiquidationRisks { get; } = [];

    [ObservableProperty] private decimal _totalValueUSDT;
    [ObservableProperty] private bool _isMonitorRunning;

    /// <summary>状态条上的运行状态标签：本环境是否有策略正在被执行。</summary>
    public string MonitorStatusText => IsMonitorRunning ? "策略运行中" : "策略未运行";

    partial void OnIsMonitorRunningChanged(bool value) => OnPropertyChanged(nameof(MonitorStatusText));

    [ObservableProperty] private DailyStats _todayStats = new();

    // 风控指标
    [ObservableProperty] private decimal _dailyLossPercent;
    [ObservableProperty] private decimal _totalPositionPercent;
    [ObservableProperty] private int _remainingDailyTrades;
    [ObservableProperty] private RiskConfig _riskConfig = new();

    /// <summary>合约名义敞口占权益百分比（现货恒为 0，状态条只在合约模式显示）。</summary>
    [ObservableProperty] private decimal _futuresNotionalPercent;

    // 派生展示属性（由 RefreshAsync 计算）
    [ObservableProperty] private decimal _todayPnlPercent;
    [ObservableProperty] private bool _isDailyLossHigh;
    [ObservableProperty] private bool _isPositionHigh;

    /// <summary>
    /// 交易所 API 数据（余额/挂单/持仓快照）本轮刷新是否失败（币安、OKX 等当前场所通用）。
    /// 失败时页面保留上一轮数据并显示陈旧提示——"数据源挂了"必须与"数据是新的"可区分。
    /// </summary>
    [ObservableProperty] private bool _isExchangeDataStale;

    /// <summary>是否存在需要关注的强平风险（控制状态条风险标签与持仓分段里风险卡片的显隐）。</summary>
    public bool HasLiquidationRisks => LiquidationRisks.Count > 0;

    /// <summary>是否有紧急级强平风险（风险标签由警告色升级为危险色；紧急级会阻止该标的自动加仓）。</summary>
    public bool HasCriticalLiquidationRisk => LiquidationRisks.Any(risk => risk.IsCritical);

    /// <summary>本监控绑定的交易环境。</summary>
    public TradingEnvironment Environment { get; }

    /// <summary>本环境是否为合约（合约才有名义敞口与强平风险，现货下状态条不显示这两项）。</summary>
    public bool IsFuturesMode => _exchangeClient.IsFutures;

    // 说明：本环境的名称由 TradingDeskPageViewModel 的环境筛选条展示，本页不再重复。
    // 说明：Human-in-the-Loop 交易确认已上移至应用级 TradeConfirmationService
    // （全局对话框，不依赖本页存活），本 ViewModel 不再订阅 ConfirmationRequested。

    public TradeMonitorViewModel(
        TradingVenueRuntime runtime,
        EmergencyStopService emergencyStopService,
        TradingHaltState haltState,
        IDialogService dialogService,
        INotificationService notificationService,
        ILogger<TradeMonitorViewModel> logger)
        : base(logger)
    {
        Environment = runtime.Environment;
        _marketMonitor = runtime.Monitor;
        _portfolioService = runtime.Portfolio;
        _exchangeClient = runtime.ExchangeClient;
        _dataService = runtime.DataService;
        _orderStateSyncService = runtime.OrderSync;
        _emergencyStopService = emergencyStopService;
        _haltState = haltState;
        _liquidationRiskEvaluator = runtime.Liquidation;
        _dialogService = dialogService;
        _notificationService = notificationService;

        _isMonitorRunning = _marketMonitor.IsRunning;
        _marketMonitor.StatusChanged += OnMonitorStatusChanged;

        // 停机状态是本页横幅与按钮的数据源；首屏加载时刷新
        _haltState.HaltStateChanged += OnHaltStateChanged;

        // 状态条与持仓分段是分区仪表盘：空态由各分区自行提示；首屏用骨架，失败用页内失败条（HasError + RetryCommand），
        // 不用居中浮层，避免盖住紧急停止与风控指标。
        // 首次加载在构造末尾发起（交易台第一次选中策略运行页签时创建），之后只有再次选中才由交易台刷新
        SetRetryCommand(RefreshAsync);
        _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync(async _ =>
        {
            await _orderStateSyncService.SyncPendingOrdersAsync(force: true);

            TodayStats = await _dataService.GetTodayStatsAsync();
            RiskConfig = await _dataService.LoadRiskConfigAsync();

            // 停机状态是页面横幅与紧急停止按钮的数据源，随刷新同步
            await _haltState.EnsureLoadedAsync();
            SyncHaltState();

            // 计算风控指标
            RemainingDailyTrades = Math.Max(0, RiskConfig.MaxDailyTrades - TodayStats.TradeCount);

            // 本地 SQLite 数据不依赖交易所 API，独立加载避免被 API 异常连带跳过
            // 持仓展示以交易所快照为准（下方 try 块内），这里只保留本地策略关联信息

            // 以下为交易所 HTTP 调用，API 未配置或网络异常时降级处理：
            // 保留上一轮数据并置陈旧标记，让"数据源失败"在 UI 上可感知，而不是伪装成最新数据
            IsExchangeDataStale = false;
            try
            {
                var summary = await _portfolioService.GetAccountBalanceSummaryAsync();
                TotalValueUSDT = summary.TotalValueUSDT;

                // 计算风控百分比指标
                if (TotalValueUSDT > 0)
                {
                    DailyLossPercent = TodayStats.TotalPnl < 0
                        ? Math.Abs(TodayStats.TotalPnl) / TotalValueUSDT * 100
                        : 0;

                    var usdtBalance = CryptoPortfolioService.GetUsdtBalance(summary);
                    var nonUsdtValue = TotalValueUSDT - usdtBalance;
                    TotalPositionPercent = nonUsdtValue / TotalValueUSDT * 100;

                    // 派生展示属性
                    TodayPnlPercent = TodayStats.TotalPnl / TotalValueUSDT * 100;
                }
                else
                {
                    TodayPnlPercent = 0;
                }

                // 风控阈值预警（达到限额 80% 视为高位）
                IsDailyLossHigh = RiskConfig.MaxDailyLossPercent > 0
                                  && DailyLossPercent / RiskConfig.MaxDailyLossPercent >= RiskWarningThreshold;
                IsPositionHigh = RiskConfig.MaxTotalPositionPercent > 0
                                 && TotalPositionPercent / RiskConfig.MaxTotalPositionPercent >= RiskWarningThreshold;

                var orders = await _exchangeClient.GetOpenOrdersAsync();
                OpenOrders.Clear();
                foreach (var o in orders)
                    OpenOrders.Add(o);

                // 持仓快照以交易所为准：含未实现盈亏、标记价、强平价与杠杆。
                // 本地 FIFO 只用于补策略归属，不作为持仓真相（外部成交会让本地账本漂移）
                var snapshotPositions = await _portfolioService.GetCurrentPositionsAsync();
                var strategyIdsBySymbol = await GetStrategyIdsBySymbolAsync();
                Positions.Clear();
                foreach (var position in snapshotPositions)
                {
                    if (strategyIdsBySymbol.TryGetValue(position.Symbol, out var strategyId))
                        position.StrategyId = strategyId;

                    Positions.Add(position);
                }

                // 强平风险快照：由周期评估器维护，此处只读取（避免页面刷新触发额外交易所查询）；只留接近 / 紧急级
                Replace(
                    LiquidationRisks,
                    _liquidationRiskEvaluator.LatestRisks.Where(risk => risk.Level != LiquidationRiskLevel.None));
                OnPropertyChanged(nameof(HasLiquidationRisks));
                OnPropertyChanged(nameof(HasCriticalLiquidationRisk));

                // 合约名义敞口：现货无杠杆敞口概念，保持 0
                FuturesNotionalPercent = 0;
                if (_exchangeClient.IsFutures && TotalValueUSDT > 0)
                {
                    var exchangePositions = await _exchangeClient.GetPositionsAsync();
                    var notional = exchangePositions.Sum(p =>
                        Math.Abs(p.PositionAmt) * (p.MarkPrice > 0 ? p.MarkPrice : p.EntryPrice));
                    FuturesNotionalPercent = notional / TotalValueUSDT * 100;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException ||
                                       ex.InnerException is InvalidOperationException)
            {
                // API 未配置场景：BinanceAuthService.EnsureConfigured 抛 InvalidOperationException
                // 被 BinanceAccountServiceBase 包装为 FriendlyException(InnerException = InvalidOperationException)
                Logger?.LogWarning("交易所 API 未配置，跳过账户余额与未完成订单加载");
                IsExchangeDataStale = true;
            }
            catch (Exception ex) when (ex is FriendlyException ||
                                       ex is HttpRequestException ||
                                       ex.InnerException is HttpRequestException)
            {
                // API 已配置但网络/请求失败：保留本地数据，仅记录日志
                Logger?.LogWarning(ex, "交易所 API 调用失败，账户余额与未完成订单未刷新");
                IsExchangeDataStale = true;
            }

            return true;
        }, "刷新交易监控");
    }

    [RelayCommand]
    private void ShowBalanceDetail()
    {
        WeakReferenceMessenger.Default.Send(new NavigationMessage("BalanceDetail", Environment));
    }

    /// <summary>
    /// 标的 → 策略 ID 映射（来自本地 FIFO 开仓记录）。
    /// 只用于在交易所持仓快照上补"这条仓位属于哪条策略"，不作为持仓真相；
    /// 同一标的有多条策略时取最近开仓的那条，手动开仓（无 StrategyId）不参与。
    /// </summary>
    private async Task<Dictionary<string, string>> GetStrategyIdsBySymbolAsync()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var openPositions = await _dataService.GetOpenPositionsAsync();
        foreach (var position in openPositions
                     .Where(p => !string.IsNullOrEmpty(p.StrategyId))
                     .OrderByDescending(p => p.OpenedAt))
        {
            map.TryAdd(position.Symbol, position.StrategyId!);
        }

        return map;
    }

    private void OnMonitorStatusChanged(bool isRunning)
    {
        // StatusChanged 由后台线程触发，需切回 UI 线程更新绑定属性
        Avalonia.Threading.Dispatcher.UIThread.Post(() => IsMonitorRunning = isRunning);
    }

    /// <summary>停机状态变化（可能来自其它页面或重启后的首次加载）时同步到绑定属性。</summary>
    private void OnHaltStateChanged(bool halted) => SyncHaltState();

    public void Dispose()
    {
        _marketMonitor.StatusChanged -= OnMonitorStatusChanged;
        _haltState.HaltStateChanged -= OnHaltStateChanged;
        GC.SuppressFinalize(this);
    }
}
