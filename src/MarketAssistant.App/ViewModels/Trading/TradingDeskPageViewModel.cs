using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Services;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 交易台：资产总览、套利雷达与策略运行共用一个导航入口和一条页签栏。
/// 交易台仅在虚拟币市场可达（导航入口按市场构建，见 MainWindowViewModel），各页签的 ViewModel 在第一次选中时才创建，
/// 进入交易台不会把所有页面的首次加载一起发出去；交易台释放时统一释放它们。
/// 套利雷达页内另有「机会 / 战绩 / 参数」三个分段：战绩懒创建，参数与机会共用雷达 ViewModel；
/// 策略运行页签按交易环境分组（<see cref="TradingRunGroup"/>）：顶部的环境筛选条列出默认环境与全部已配置交易所的环境，
/// 默认环境排第一、默认选中；每个分组第一次选中时创建策略配置、交易监控与成交绩效三个 ViewModel，各环境并行运行、互不影响。
/// 页内分「策略 / 持仓与挂单 / 成交记录 / 对冲组 / 风控」五段，状态条固定在分段之上，各段只切可见性（输入与滚动位置保留）；
/// 策略与风控共用策略配置 ViewModel；对冲组跨越两个交易环境，不属于任何环境分组，整个交易台只有一个 <see cref="HedgeGroupsViewModel"/>。
/// 它随交易台创建（只读一次本地对冲组表）而不等策略运行页签：有孤腿时，页签栏下方在任何页签上都给出横幅，
/// 孤腿是带着真实敞口的状态，不该要求用户先点进某个页签才看得见。页签栏右侧的环境标签是「默认环境」，不决定订单发往哪里。
/// 交易场所、模式与 API 密钥不属于任何页签，是页签栏右侧入口打开的二级页面（交易所接入）。
/// </summary>
public partial class TradingDeskPageViewModel : ViewModelBase, IDisposable, INavigationAware
{
    private readonly IPageViewModelFactory _pageViewModelFactory;
    private readonly TradingEnvironmentService _tradingEnvironmentService;
    private readonly TradingRuntimes _tradingRuntimes;

    public override string Title => "交易台";

    public IReadOnlyList<TradingDeskTabItem> Tabs { get; }

    [ObservableProperty]
    private PortfolioPageViewModel? _portfolio;

    [ObservableProperty]
    private ArbitrageRadarPageViewModel? _radar;

    [ObservableProperty]
    private RadarRecordPageViewModel? _radarRecords;

    /// <summary>跨环境的对冲组：随交易台创建，孤腿横幅与「对冲组」分段共用它。</summary>
    public HedgeGroupsViewModel? HedgeGroups { get; }

    /// <summary>策略运行页的环境分组：默认环境在最前，其余是已配置交易所的环境。第一次打开策略运行页签时才建立。</summary>
    public ObservableCollection<TradingRunGroup> RunGroups { get; } = [];

    /// <summary>当前选中的环境分组；策略运行页的状态条、四个分段与风控头部都跟随它。</summary>
    [ObservableProperty]
    private TradingRunGroup? _selectedRunGroup;

    /// <summary>选中分组的策略配置（分组第一次选中时创建）。</summary>
    public StrategyConfigViewModel? StrategyConfig => SelectedRunGroup?.StrategyConfig;

    /// <summary>选中分组的交易监控。</summary>
    public TradeMonitorViewModel? TradeMonitor => SelectedRunGroup?.TradeMonitor;

    /// <summary>选中分组的成交记录与绩效。</summary>
    public TradeHistoryViewModel? TradeHistory => SelectedRunGroup?.TradeHistory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsPortfolioTabSelected),
        nameof(IsRadarTabSelected),
        nameof(IsRunTabSelected))]
    private TradingDeskTab _selectedTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsOpportunitiesSegmentSelected),
        nameof(IsRadarRecordsSegmentSelected),
        nameof(IsRadarSettingsSegmentSelected))]
    private RadarSegment _selectedRadarSegment;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsRunStrategiesSegmentSelected),
        nameof(IsRunPositionsSegmentSelected),
        nameof(IsRunRecordsSegmentSelected),
        nameof(IsRunHedgesSegmentSelected),
        nameof(IsRunRiskSegmentSelected))]
    private RunSegment _selectedRunSegment;

    /// <summary>页签栏右侧的环境标签：用户的默认环境（资产总览读它的余额，新建策略与策略运行页默认选中它）。</summary>
    [ObservableProperty]
    private string _currentTradingModeText = string.Empty;

    [ObservableProperty]
    private string _tradingModeDescription = string.Empty;

    /// <summary>
    /// 默认环境的报价币种说明：Hyperliquid 以 USDC 计价，适配器按 1:1 报告为 USDT，界面各处的单位仍写 USDT，
    /// 所以在环境标签旁常驻说明；其他环境为空（<c>StatusTag</c> 文本为空时不显示）。
    /// </summary>
    [ObservableProperty]
    private string _quoteAssetNote = string.Empty;

    public bool IsPortfolioTabSelected => SelectedTab == TradingDeskTab.Portfolio;
    public bool IsRadarTabSelected => SelectedTab == TradingDeskTab.Radar;
    public bool IsRunTabSelected => SelectedTab == TradingDeskTab.Run;
    public bool IsOpportunitiesSegmentSelected => SelectedRadarSegment == RadarSegment.Opportunities;
    public bool IsRadarRecordsSegmentSelected => SelectedRadarSegment == RadarSegment.Records;
    public bool IsRadarSettingsSegmentSelected => SelectedRadarSegment == RadarSegment.Settings;
    public bool IsRunStrategiesSegmentSelected => SelectedRunSegment == RunSegment.Strategies;
    public bool IsRunPositionsSegmentSelected => SelectedRunSegment == RunSegment.Positions;
    public bool IsRunRecordsSegmentSelected => SelectedRunSegment == RunSegment.Records;
    public bool IsRunHedgesSegmentSelected => SelectedRunSegment == RunSegment.Hedges;
    public bool IsRunRiskSegmentSelected => SelectedRunSegment == RunSegment.Risk;
    public bool IsTestnetTradingMode => _tradingEnvironmentService.DefaultEnvironment.IsTestnet;

    public TradingDeskPageViewModel(
        IPageViewModelFactory pageViewModelFactory,
        TradingEnvironmentService tradingEnvironmentService,
        TradingRuntimes tradingRuntimes,
        ILogger<TradingDeskPageViewModel> logger)
        : base(logger)
    {
        _pageViewModelFactory = pageViewModelFactory;
        _tradingEnvironmentService = tradingEnvironmentService;
        _tradingRuntimes = tradingRuntimes;

        Tabs =
        [
            new(TradingDeskTab.Portfolio, "资产总览"),
            new(TradingDeskTab.Radar, "套利雷达"),
            new(TradingDeskTab.Run, "策略运行"),
        ];
        HedgeGroups = _pageViewModelFactory.Create<HedgeGroupsViewModel>();

        _tradingEnvironmentService.DefaultEnvironmentChanged += OnDefaultEnvironmentChanged;
        UpdateDefaultEnvironmentState(_tradingEnvironmentService.DefaultEnvironment);

        OpenTab(SelectedTab);
    }

    [RelayCommand]
    private void SelectTab(TradingDeskTab tab) => SelectedTab = tab;

    /// <summary>
    /// 打开「交易所接入」二级页面：交易场所与模式是全应用共用的，密钥是资产总览读余额的前提，
    /// 所以它不挂在任何页签下，入口就在页签栏右侧（与环境标签同位）。
    /// </summary>
    [RelayCommand]
    private void OpenExchangeConnection() =>
        WeakReferenceMessenger.Default.Send(new NavigationMessage("ExchangeConnection"));

    /// <summary>打开「监控地址」二级页面：添加与删除只读监控地址，入口与交易所接入同位。</summary>
    [RelayCommand]
    private void OpenWatchAddresses() =>
        WeakReferenceMessenger.Default.Send(new NavigationMessage("WatchAddresses"));

    /// <summary>切换雷达页内的分段：第一次选中时创建，再次选中才刷新。</summary>
    [RelayCommand]
    private void SelectRadarSegment(RadarSegment segment)
    {
        SelectedRadarSegment = segment;
        OpenRadarSegment(segment);
    }

    /// <summary>切换策略运行页内的分段：ViewModel 已随页签创建，这里只切可见性。</summary>
    [RelayCommand]
    private void SelectRunSegment(RunSegment segment) => SelectedRunSegment = segment;

    /// <summary>孤腿横幅的「去处理」：横幅在任何页签上都可能出现，先切到策略运行页签，再落到「对冲组」分段。</summary>
    [RelayCommand]
    private void ShowOrphanedHedges()
    {
        SelectedTab = TradingDeskTab.Run;
        SelectedRunSegment = RunSegment.Hedges;
    }

    partial void OnSelectedTabChanged(TradingDeskTab value) => OpenTab(value);

    /// <summary>
    /// 切到某个页签：第一次选中时创建它的 ViewModel（构造里自行完成首次加载），
    /// 已创建的页签只有再次选中才刷新，保持"进入就是新数据"。
    /// </summary>
    private void OpenTab(TradingDeskTab tab)
    {
        foreach (var item in Tabs)
            item.IsSelected = item.Tab == tab;

        switch (tab)
        {
            case TradingDeskTab.Portfolio:
                if (Portfolio is null)
                    Portfolio = _pageViewModelFactory.Create<PortfolioPageViewModel>();
                else
                    Portfolio.RefreshCommand.Execute(null);
                break;
            case TradingDeskTab.Radar:
                // 雷达机会由扫描服务推送给 ViewModel；页签内部的分段各自懒创建
                Radar ??= _pageViewModelFactory.Create<ArbitrageRadarPageViewModel>();
                OpenRadarSegment(SelectedRadarSegment);
                break;
            case TradingDeskTab.Run:
                // 每次进入都对齐环境分组（用户可能刚在「交易所接入」配好了新环境），再打开选中的分组：
                // 第一次创建它的三个 ViewModel，再次选中刷新，策略区的表单与未保存的风控设置不被覆盖。
                // 对冲组不属于任何环境，随交易台创建；它自己订阅对冲服务与监控，组一变化就刷新，不需要在这里再刷
                SyncRunGroups();
                OpenSelectedRunGroup();
                break;
        }
    }

    /// <summary>
    /// 雷达页的分段：机会与估算与告警分段只切可见性（结果由扫描服务推送，两者共用雷达 ViewModel），
    /// 战绩分段第一次选中时创建并首次加载，再次选中才刷新。
    /// </summary>
    private void OpenRadarSegment(RadarSegment segment)
    {
        if (segment != RadarSegment.Records)
            return;

        if (RadarRecords is null)
            RadarRecords = _pageViewModelFactory.Create<RadarRecordPageViewModel>();
        else
            RadarRecords.RefreshCommand.Execute(null);
    }

    /// <summary>
    /// 对齐环境分组与环境筛选条：默认环境排第一且始终列出，其后是已配置交易所的环境；
    /// 已不再需要的分组（如删掉了某环境的密钥）连同它的 ViewModel 一并释放，选中的分组被释放时回到默认环境。
    /// </summary>
    private void SyncRunGroups()
    {
        var defaultEnvironment = _tradingEnvironmentService.DefaultEnvironment;
        List<TradingEnvironment> desired =
        [
            defaultEnvironment,
            .. _tradingRuntimes.ConfiguredEnvironments.Where(environment => environment != defaultEnvironment)
        ];

        foreach (var stale in RunGroups.Where(group => !desired.Contains(group.Environment)).ToList())
        {
            RunGroups.Remove(stale);
            stale.Dispose();
        }

        for (var index = 0; index < desired.Count; index++)
        {
            var group = RunGroups.FirstOrDefault(candidate => candidate.Environment == desired[index]);
            if (group is null)
                RunGroups.Insert(index, new TradingRunGroup(desired[index]));
            else if (RunGroups.IndexOf(group) != index)
                RunGroups.Move(RunGroups.IndexOf(group), index);
        }

        foreach (var group in RunGroups)
            group.IsDefault = group.Environment == defaultEnvironment;

        SelectedRunGroup = SelectedRunGroup is { } selected && RunGroups.Contains(selected) ? selected : RunGroups[0];
    }

    partial void OnSelectedRunGroupChanged(TradingRunGroup? oldValue, TradingRunGroup? newValue)
    {
        oldValue?.IsSelected = false;
        newValue?.IsSelected = true;
    }

    /// <summary>选中环境筛选条上的一个分组；再次点击已选中的分组等同刷新。</summary>
    [RelayCommand]
    private void SelectRunGroup(TradingRunGroup group)
    {
        SelectedRunGroup = group;
        OpenSelectedRunGroup();
    }

    /// <summary>打开选中的分组（第一次创建 ViewModel，之后刷新），并通知三个转发属性：它们在分组打开前后可能不同。</summary>
    private void OpenSelectedRunGroup()
    {
        SelectedRunGroup?.Open(_pageViewModelFactory, _tradingRuntimes);
        OnPropertyChanged(nameof(StrategyConfig));
        OnPropertyChanged(nameof(TradeMonitor));
        OnPropertyChanged(nameof(TradeHistory));
    }

    /// <summary>DefaultEnvironmentChanged 可能由后台线程触发，绑定属性更新必须切回 UI 线程。</summary>
    private void OnDefaultEnvironmentChanged(TradingEnvironment environment) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyDefaultEnvironmentChange(environment));

    private void ApplyDefaultEnvironmentChange(TradingEnvironment environment)
    {
        UpdateDefaultEnvironmentState(environment);
        if (RunGroups.Count == 0)
            return; // 策略运行页签还没打开过，打开时自然按新的默认环境建立分组

        // 默认环境就是默认筛选：用户刚指定它，回到策略运行页时直接看到它的分组
        SyncRunGroups();
        SelectedRunGroup = RunGroups[0];
        OpenSelectedRunGroup();
    }

    private void UpdateDefaultEnvironmentState(TradingEnvironment environment)
    {
        CurrentTradingModeText = $"默认 · {TradingEnvironmentService.GetDisplayName(environment)}";
        TradingModeDescription =
            $"默认环境：{TradingEnvironmentService.GetDescription(environment)}\n" +
            "资产总览读取它的余额；策略运行页默认选中它，页内可切换到其他已配置的环境。";
        QuoteAssetNote = environment.Venue == TradingVenue.Hyperliquid ? "USDC 按 1:1 显示为 USDT" : string.Empty;
        OnPropertyChanged(nameof(IsTestnetTradingMode));
    }

    /// <summary>
    /// 导航参数有两种：从标的详情页携带资产进入（切到策略运行页签的「策略」分段并预填交易对），
    /// 或其它页面指定要打开的页签（如告警历史跳套利雷达）；从侧栏进入时没有参数。
    /// GoBack 重新激活时框架会把最初的参数再传一遍，此时不能再次覆盖用户已切换的页签和改过的交易对，
    /// 只刷新已有的资产总览（用户可能刚在二级页面添加了监控地址或接入了交易所）。
    /// </summary>
    public void OnNavigatedTo(object? parameter, bool isReactivation)
    {
        if (isReactivation)
        {
            // 从二级页面（监控地址 / 交易所接入）返回：不覆盖已切的页签与分段，只刷新已有资产总览，
            // 让刚添加的地址或刚接入的交易所账户立刻反映到估值里。
            Portfolio?.RefreshCommand.Execute(null);
            return;
        }

        switch (parameter)
        {
            case AssetNavigationParameter asset:
                SelectedTab = TradingDeskTab.Run;
                SelectedRunSegment = RunSegment.Strategies;
                // 预填的交易对在新建策略表单里，表单收起时用户根本看不到它
                StrategyConfig!.NewSymbol = asset.Code;
                StrategyConfig.IsCreating = true;
                break;
            case TradingDeskTab tab:
                SelectedTab = tab;
                break;
        }
    }

    public void OnNavigatedFrom()
    {
    }

    public void Dispose()
    {
        _tradingEnvironmentService.DefaultEnvironmentChanged -= OnDefaultEnvironmentChanged;
        // 以下子 ViewModel 订阅了单例服务的事件，需一并释放避免泄漏；没选中过的页签与分组尚未创建
        Radar?.Dispose();
        HedgeGroups?.Dispose();
        foreach (var group in RunGroups)
            group.Dispose();
        GC.SuppressFinalize(this);
    }
}
