using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MarketAssistant.Services;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 策略运行页的一个环境分组：该环境的策略配置、交易监控与成交记录三个 ViewModel。
/// 分组随环境筛选条列出；ViewModel 第一次选中该分组时才创建（构造里自行完成首次加载），之后再次选中才刷新。
/// 三个 ViewModel 都绑定同一个环境的运行时，各分组并行运行、互不影响。
/// </summary>
public sealed partial class TradingRunGroup : ObservableObject, IDisposable
{
    public TradingRunGroup(TradingEnvironment environment)
    {
        Environment = environment;
        DisplayName = TradingEnvironmentService.GetDisplayName(environment);
        Description = TradingEnvironmentService.GetDescription(environment);
        QuoteAssetNote = environment.Venue == TradingVenue.Hyperliquid ? "USDC 按 1:1 显示为 USDT" : string.Empty;
    }

    public TradingEnvironment Environment { get; }

    public string DisplayName { get; }

    public string Description { get; }

    /// <summary>
    /// 报价币种说明：Hyperliquid 以 USDC 计价，适配器按 1:1 报告为 USDT，界面各处的单位仍写 USDT；
    /// 其他环境为空（<c>StatusTag</c> 文本为空时不显示）。
    /// </summary>
    public string QuoteAssetNote { get; }

    /// <summary>虚拟资金环境（测试网 / Demo）；实盘动用真实资金，界面用危险色区分。</summary>
    public bool IsTestnet => Environment.IsTestnet;

    /// <summary>是否为用户的默认环境（环境筛选条里排第一、新进入策略运行页时默认选中）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipText))]
    private bool _isDefault;

    [ObservableProperty]
    private bool _isSelected;

    public string ChipText => IsDefault ? $"{DisplayName} · 默认" : DisplayName;

    public StrategyConfigViewModel? StrategyConfig { get; private set; }

    public TradeMonitorViewModel? TradeMonitor { get; private set; }

    public TradeHistoryViewModel? TradeHistory { get; private set; }

    /// <summary>
    /// 打开分组：第一次创建三个 ViewModel 并接上联动；已创建的只刷新交易监控、成交记录并重读策略列表，
    /// 策略区的表单与未保存的风控设置不被覆盖。
    /// </summary>
    public void Open(IPageViewModelFactory pageViewModelFactory, TradingRuntimes runtimes)
    {
        if (TradeMonitor is not null)
        {
            TradeMonitor.RefreshCommand.Execute(null);
            TradeHistory!.RefreshCommand.Execute(null);
            StrategyConfig!.ReloadStrategiesCommand.Execute(null);
            return;
        }

        var runtime = runtimes.GetRuntime(Environment);
        StrategyConfig = pageViewModelFactory.Create<StrategyConfigViewModel>(
            runtime, () => runtimes.IsEnvironmentConfigured(Environment));
        TradeMonitor = pageViewModelFactory.Create<TradeMonitorViewModel>(runtime);
        TradeHistory = pageViewModelFactory.Create<TradeHistoryViewModel>(runtime);
        TradeMonitor.PropertyChanged += OnTradeMonitorPropertyChanged;
        StrategyConfig.RiskConfigSaved += OnRiskConfigSaved;
    }

    /// <summary>紧急停止与解除会批量改变策略状态：停机状态一变，同组策略区的列表就重读，不再显示已被暂停的“运行中”。</summary>
    private void OnTradeMonitorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TradeMonitorViewModel.IsTradingHalted))
            StrategyConfig!.ReloadStrategiesCommand.Execute(null);
    }

    /// <summary>风控保存后立即刷新交易监控：状态条的上限与变色阈值来自风控配置，监控只在刷新时读取它。</summary>
    private void OnRiskConfigSaved() => TradeMonitor!.RefreshCommand.Execute(null);

    public void Dispose()
    {
        // 子 ViewModel 订阅了单例服务的事件，需释放避免泄漏；没打开过的分组尚未创建。
        // 两条联动必须先于任何子 ViewModel 的释放退订：释放期间停机状态仍可能同步变化，
        // 迟退订会让已释放的 StrategyConfig 再执行一次重读，两个旧实例也会互相牵住延迟回收
        TradeMonitor?.PropertyChanged -= OnTradeMonitorPropertyChanged;
        StrategyConfig?.RiskConfigSaved -= OnRiskConfigSaved;
        StrategyConfig?.Dispose();
        TradeMonitor?.Dispose();
    }
}
