using System.Reflection;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

/// <summary>
/// 交易台：三个页签固定、各页签的 ViewModel 只在第一次选中时创建；策略运行页签按交易环境分组，
/// 环境筛选条里默认环境排第一、其后是已配置交易所的环境，每个分组第一次选中时才创建自己的三个 ViewModel
/// （策略配置、交易监控、成交记录，都绑定该环境自己的运行时），各环境并行、互不影响。
/// 从标的详情携带资产进入时预填策略运行页签的交易对，且 GoBack 重新激活不覆盖用户当前的操作。
/// 子 ViewModel 的构造函数会发起网络或数据库加载，这里用不执行构造函数的空实例顶替，只验证交易台何时创建它们；
/// 空实例上的命令会去执行真实的刷新逻辑而崩溃，所以需要验证"再次选中会刷新"的用例改用真实的策略配置 ViewModel，
/// 并把空监控与空成交记录实例上的刷新命令换成只计数的命令，见各用例。
/// 交易所接入（场所 / 模式 / API 密钥）不占页签，是页签栏右侧入口打开的二级页面，交易台不为它创建 ViewModel。
/// </summary>
[TestClass]
public sealed class TradingDeskPageViewModelTest
{
    private static readonly TradingEnvironment BinanceDemo = new(TradingVenue.Binance, TradingMode.SpotDemo);
    private static readonly TradingEnvironment BinanceLive = new(TradingVenue.Binance, TradingMode.LiveSpot);
    private static readonly TradingEnvironment OkxLive = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment HyperliquidTestnet = new(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet);

    private readonly List<IDisposable> _disposables = [];
    private int _portfolioRefreshes;
    private Mock<IPageViewModelFactory> _factory = null!;
    private Mock<TradingRuntimes> _runtimes = null!;
    private TradingEnvironmentService _environmentService = null!;

    [TestInitialize]
    public void Setup()
    {
        _factory = new Mock<IPageViewModelFactory>();
        _factory.Setup(factory => factory.Create<PortfolioPageViewModel>()).Returns(() => CreatePortfolioWithCountingRefresh());
        _factory.Setup(factory => factory.Create<ArbitrageRadarPageViewModel>()).Returns(Uninitialized<ArbitrageRadarPageViewModel>);
        _factory.Setup(factory => factory.Create<RadarRecordPageViewModel>()).Returns(Uninitialized<RadarRecordPageViewModel>);
        _factory.Setup(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>())).Returns(Uninitialized<StrategyConfigViewModel>);
        _factory.Setup(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>())).Returns(Uninitialized<TradeMonitorViewModel>);
        _factory.Setup(factory => factory.Create<TradeHistoryViewModel>(It.IsAny<object[]>())).Returns(Uninitialized<TradeHistoryViewModel>);
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
    }

    private static T Uninitialized<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    /// <summary>传给工厂的第一个参数就是该分组所属环境的运行时。</summary>
    private static TradingEnvironment EnvironmentOf(object[] arguments) => ((TradingVenueRuntime)arguments[0]).Environment;

    private TradingDeskPageViewModel CreateHub(
        MarketType market,
        TradingEnvironment? defaultEnvironment = null,
        params TradingEnvironment[] configured)
    {
        var setting = new UserSetting { CurrentMarketType = market };
        if (defaultEnvironment is { } selected)
        {
            setting.CryptoTradingVenue = selected.Venue;
            setting.CryptoTradingMode = selected.Mode;
        }

        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting).Returns(setting);
        _environmentService = new TradingEnvironmentService(settings.Object, NullLogger<TradingEnvironmentService>.Instance);

        // 运行时按需构造（默认环境即使没配置密钥也能取到），ConfiguredEnvironments 只列已配置的
        var all = new[] { _environmentService.DefaultEnvironment }.Concat(configured).Distinct().ToArray();
        _runtimes = TradingRuntimeTestKit.CreateRuntimes([.. all.Select(environment => TradingRuntimeTestKit.CreateRuntime(environment))]);
        _runtimes.SetupGet(runtimes => runtimes.ConfiguredEnvironments).Returns([.. configured]);

        return new TradingDeskPageViewModel(
            _factory.Object,
            _environmentService,
            _runtimes.Object,
            NullLogger<TradingDeskPageViewModel>.Instance);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Crypto_ShouldShowThreeTabsInOrderWithPortfolioSelected()
    {
        var hub = CreateHub(MarketType.Crypto);

        CollectionAssert.AreEqual(
            new[] { TradingDeskTab.Portfolio, TradingDeskTab.Radar, TradingDeskTab.Run },
            hub.Tabs.Select(tab => tab.Tab).ToArray());
        CollectionAssert.AreEqual(
            new[] { "资产总览", "套利雷达", "策略运行" },
            hub.Tabs.Select(tab => tab.Title).ToArray());
        Assert.AreEqual(TradingDeskTab.Portfolio, hub.SelectedTab);
        Assert.AreEqual(TradingDeskTab.Portfolio, hub.Tabs.Single(tab => tab.IsSelected).Tab);
        Assert.IsTrue(hub.IsPortfolioTabSelected);
        Assert.AreEqual(RadarSegment.Opportunities, hub.SelectedRadarSegment, "雷达默认落在机会分段");
        Assert.AreEqual(RunSegment.Strategies, hub.SelectedRunSegment, "策略运行默认落在策略分段");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingVenue.Binance, TradingMode.LiveFutures, false, DisplayName = "Binance：金额本来就是 USDT，不需要说明")]
    [DataRow(TradingVenue.Okx, TradingMode.FuturesTestnet, false, DisplayName = "OKX Demo：金额本来就是 USDT，不需要说明")]
    [DataRow(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet, true, DisplayName = "Hyperliquid：以 USDC 计价，要在环境标签旁说明按 1:1 显示为 USDT")]
    public void QuoteAssetNote_ShouldExplainUsdcOnlyOnHyperliquid(TradingVenue venue, TradingMode mode, bool expectsNote)
    {
        var hub = CreateHub(MarketType.Crypto, new TradingEnvironment(venue, mode));

        if (expectsNote)
        {
            StringAssert.Contains(hub.QuoteAssetNote, "USDC");
            StringAssert.Contains(hub.QuoteAssetNote, "USDT");
        }
        else
        {
            Assert.AreEqual(string.Empty, hub.QuoteAssetNote, "空文本让标签整枚隐藏，非 Hyperliquid 环境页头不能多出一个说明");
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void EnvironmentLabel_ShouldNameTheDefaultEnvironmentAsDefault()
    {
        var hub = CreateHub(MarketType.Crypto, OkxLive);

        Assert.AreEqual("默认 · OKX 实盘合约", hub.CurrentTradingModeText, "页签栏右侧的标签只表达默认环境，不再冒充“当前下单环境”");
        Assert.IsFalse(hub.IsTestnetTradingMode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Construct_ShouldCreateOnlyPortfolioAndTheCrossEnvironmentHedgeGroups()
    {
        // 空实例没有可退订的依赖，释放链路用例不配置它：未配置时工厂返回 null，交易台照常构造
        _factory.Setup(factory => factory.Create<HedgeGroupsViewModel>()).Returns(Uninitialized<HedgeGroupsViewModel>);
        var hub = CreateHub(MarketType.Crypto);

        Assert.IsNotNull(hub.Portfolio);
        Assert.IsNotNull(hub.HedgeGroups, "孤腿横幅要在任何页签上都出得来，对冲组随交易台创建而不是等策略运行页签");
        Assert.IsNull(hub.Radar);
        Assert.IsEmpty(hub.RunGroups, "策略运行页签没打开过，环境分组与它们的 ViewModel 都还不存在");
        Assert.IsNull(hub.StrategyConfig);
        Assert.IsNull(hub.TradeMonitor);
        Assert.IsNull(hub.TradeHistory);
        _factory.Verify(factory => factory.Create<PortfolioPageViewModel>(), Times.Once);
        _factory.Verify(factory => factory.Create<HedgeGroupsViewModel>(), Times.Once);
        _factory.VerifyNoOtherCalls();
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectTab_ShouldCreateOnFirstSelectionOnlyAndSwitchVisibleTab()
    {
        var hub = CreateHub(MarketType.Crypto);
        var changed = new List<string?>();
        hub.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        var radar = hub.Radar;
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);

        Assert.IsNotNull(radar);
        Assert.AreSame(radar, hub.Radar, "再次选中不能重建，页签内的输入与展开状态要保留");
        _factory.Verify(factory => factory.Create<ArbitrageRadarPageViewModel>(), Times.Once);
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()), Times.Once);
        Assert.IsTrue(hub.IsRadarTabSelected);
        Assert.IsFalse(hub.IsPortfolioTabSelected);
        Assert.IsFalse(hub.IsRunTabSelected);
        Assert.AreEqual(TradingDeskTab.Radar, hub.Tabs.Single(tab => tab.IsSelected).Tab);
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRadarTabSelected), "视图靠它切换内容区的可见性");
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunTabSelected));
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsPortfolioTabSelected));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectTab_Run_ShouldCreateTheDefaultGroupsThreeViewModelsBoundToItsOwnRuntime()
    {
        var hub = CreateHub(MarketType.Crypto, OkxLive);

        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        Assert.IsNotNull(hub.StrategyConfig);
        Assert.IsNotNull(hub.TradeMonitor);
        Assert.IsNotNull(hub.TradeHistory, "成交与绩效是策略执行结果，和策略运行同一页");
        Assert.IsTrue(hub.IsRunTabSelected);
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(
            It.Is<object[]>(arguments => EnvironmentOf(arguments) == OkxLive)), Times.Once);
        _factory.Verify(factory => factory.Create<TradeMonitorViewModel>(
            It.Is<object[]>(arguments => EnvironmentOf(arguments) == OkxLive)), Times.Once);
        _factory.Verify(factory => factory.Create<TradeHistoryViewModel>(
            It.Is<object[]>(arguments => EnvironmentOf(arguments) == OkxLive)), Times.Once);
        _factory.Verify(factory => factory.Create<ApiKeyConfigViewModel>(), Times.Never,
            "交易所接入是页签栏右侧入口打开的二级页面，不由交易台创建");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectTab_Run_ShouldListTheDefaultEnvironmentFirstThenTheConfiguredOnes()
    {
        var hub = CreateHub(MarketType.Crypto, OkxLive, BinanceLive, OkxLive, HyperliquidTestnet);

        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        CollectionAssert.AreEqual(
            new[] { OkxLive, BinanceLive, HyperliquidTestnet },
            hub.RunGroups.Select(group => group.Environment).ToArray(),
            "默认环境排第一，其余按已配置顺序，同一环境不重复列出");
        Assert.AreSame(hub.RunGroups[0], hub.SelectedRunGroup, "进入策略运行页默认选中默认环境的分组");
        Assert.AreEqual(1, hub.RunGroups.Count(group => group.IsDefault));
        Assert.IsTrue(hub.RunGroups[0].IsDefault);
        Assert.AreEqual("OKX 实盘合约 · 默认", hub.RunGroups[0].ChipText);
        Assert.AreEqual("Binance 实盘现货", hub.RunGroups[1].ChipText);
        Assert.AreEqual(1, hub.RunGroups.Count(group => group.IsSelected));
        Assert.IsTrue(hub.RunGroups[0].IsSelected);
        Assert.IsFalse(hub.RunGroups[0].IsTestnet, "实盘分组动用真实资金，界面用危险色区分");
        Assert.IsTrue(hub.RunGroups[2].IsTestnet, "测试网分组用虚拟资金的标记区分");
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()), Times.Once,
            "只有选中的分组才创建 ViewModel，其余环境不白白发起首次加载");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectTab_Run_WhenTheDefaultEnvironmentIsNotConfigured_ShouldStillListItFirst()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceDemo, OkxLive);

        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        CollectionAssert.AreEqual(
            new[] { BinanceDemo, OkxLive },
            hub.RunGroups.Select(group => group.Environment).ToArray(),
            "没配密钥的默认环境也要有分组：页面要能告诉用户这里还没有连接，而不是凭空消失");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectRunGroup_ShouldCreateTheOtherGroupsViewModelsOnFirstSelectionAndSwitchTheForwarders()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceLive, OkxLive, HyperliquidTestnet);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        var defaultStrategyConfig = hub.StrategyConfig;
        var defaultMonitor = hub.TradeMonitor;
        var changed = new List<string?>();
        hub.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        var okxGroup = hub.RunGroups.Single(group => group.Environment == OkxLive);

        hub.SelectRunGroupCommand.Execute(okxGroup);

        Assert.AreSame(okxGroup, hub.SelectedRunGroup);
        Assert.IsTrue(okxGroup.IsSelected);
        Assert.IsFalse(hub.RunGroups[0].IsSelected);
        Assert.IsNotNull(hub.StrategyConfig);
        Assert.AreNotSame(defaultStrategyConfig, hub.StrategyConfig, "状态条与四个分段跟随选中的分组，不同环境各用各的 ViewModel");
        Assert.AreNotSame(defaultMonitor, hub.TradeMonitor);
        Assert.AreSame(okxGroup.StrategyConfig, hub.StrategyConfig);
        CollectionAssert.IsSubsetOf(
            new[]
            {
                nameof(TradingDeskPageViewModel.SelectedRunGroup),
                nameof(TradingDeskPageViewModel.StrategyConfig),
                nameof(TradingDeskPageViewModel.TradeMonitor),
                nameof(TradingDeskPageViewModel.TradeHistory)
            },
            changed);
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(
            It.Is<object[]>(arguments => EnvironmentOf(arguments) == OkxLive)), Times.Once);
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(
            It.Is<object[]>(arguments => EnvironmentOf(arguments) == HyperliquidTestnet)), Times.Never,
            "没选中过的分组保持未创建");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectRunGroup_AlreadyOpened_ShouldRefreshItsViewModelsInsteadOfRecreatingThem()
    {
        var strategyConfigs = UseRealStrategyConfigs();
        var monitorRefreshes = new Dictionary<TradingEnvironment, int>();
        var historyRefreshes = new Dictionary<TradingEnvironment, int>();
        UseCountingRefreshes(monitorRefreshes, historyRefreshes);
        var hub = CreateHub(MarketType.Crypto, BinanceLive, OkxLive);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        var okxGroup = hub.RunGroups.Single(group => group.Environment == OkxLive);
        hub.SelectRunGroupCommand.Execute(okxGroup);
        var okxStrategyConfig = okxGroup.StrategyConfig;

        hub.SelectRunGroupCommand.Execute(hub.RunGroups[0]);
        hub.SelectRunGroupCommand.Execute(okxGroup);

        Assert.AreSame(okxStrategyConfig, hub.StrategyConfig, "再次选中不重建，表单与未保存的风险设置要保留");
        Assert.HasCount(2, strategyConfigs, "每个环境只创建过一组 ViewModel");
        Assert.AreEqual(1, monitorRefreshes[OkxLive], "再次选中某个环境只刷新它自己的监控");
        Assert.AreEqual(1, historyRefreshes[OkxLive]);
        Assert.AreEqual(1, monitorRefreshes[BinanceLive], "回到默认环境同样只刷新默认环境自己的监控");
        _factory.Verify(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>()), Times.Exactly(2));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectTab_Run_WhenAnEnvironmentIsNoLongerConfigured_ShouldDropItsGroupAndKeepTheOthers()
    {
        UseCountingRefreshes(new(), new());
        UseRealStrategyConfigs();
        var hub = CreateHub(MarketType.Crypto, BinanceLive, OkxLive, HyperliquidTestnet);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        Assert.HasCount(3, hub.RunGroups);

        // 用户在「交易所接入」里清掉了 Hyperliquid 测试网的凭证，回到策略运行页时筛选条要跟着少一个
        _runtimes.SetupGet(runtimes => runtimes.ConfiguredEnvironments).Returns([OkxLive]);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        CollectionAssert.AreEqual(
            new[] { BinanceLive, OkxLive },
            hub.RunGroups.Select(group => group.Environment).ToArray());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OpenExchangeConnection_ShouldNavigateToTheSecondaryPage()
    {
        string? received = null;
        var recipient = new object();
        WeakReferenceMessenger.Default.Register<NavigationMessage>(
            recipient, (_, message) => received = message.PageName == "ExchangeConnection" ? message.PageName : received);
        try
        {
            var hub = CreateHub(MarketType.Crypto);

            hub.OpenExchangeConnectionCommand.Execute(null);

            Assert.AreEqual("ExchangeConnection", received, "密钥与默认环境不属于任何页签，走导航消息打开二级页面");
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<NavigationMessage>(recipient);
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OpenWatchAddresses_ShouldNavigateToTheSecondaryPage()
    {
        string? received = null;
        var recipient = new object();
        WeakReferenceMessenger.Default.Register<NavigationMessage>(
            recipient, (_, message) => received = message.PageName == "WatchAddresses" ? message.PageName : received);
        try
        {
            var hub = CreateHub(MarketType.Crypto);

            hub.OpenWatchAddressesCommand.Execute(null);

            Assert.AreEqual("WatchAddresses", received, "监控地址的添加与删除不属于任何页签，走导航消息打开二级页面");
            _factory.Verify(factory => factory.Create<WatchAddressPageViewModel>(), Times.Never,
                "监控地址是页签栏右侧入口打开的二级页面，不由交易台创建");
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<NavigationMessage>(recipient);
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Reactivation_ShouldRefreshPortfolioWithoutChangingTheSelectedTab()
    {
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        Assert.AreEqual(0, _portfolioRefreshes);

        // 从监控地址 / 交易所接入二级页面 GoBack 回来：刚改的来源要立刻反映到资产总览
        hub.OnNavigatedTo(null, isReactivation: true);

        Assert.AreEqual(1, _portfolioRefreshes, "重新激活时刷新已有的资产总览");
        Assert.AreEqual(TradingDeskTab.Radar, hub.SelectedTab, "刷新不能把用户已切的页签拉回去");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectRadarSegment_Records_ShouldCreateRadarRecordsOnFirstSelectionOnly()
    {
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);

        Assert.IsTrue(hub.IsOpportunitiesSegmentSelected);
        Assert.IsNull(hub.RadarRecords, "战绩分段没打开前不创建，避免白白发起评估请求");

        hub.SelectRadarSegmentCommand.Execute(RadarSegment.Records);

        Assert.IsTrue(hub.IsRadarRecordsSegmentSelected);
        Assert.IsFalse(hub.IsOpportunitiesSegmentSelected);
        Assert.IsNotNull(hub.RadarRecords);
        _factory.Verify(factory => factory.Create<RadarRecordPageViewModel>(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectRunSegment_ShouldSwitchVisibleSegmentWithoutRecreatingAnything()
    {
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        var changed = new List<string?>();
        hub.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        hub.SelectRunSegmentCommand.Execute(RunSegment.Positions);

        Assert.IsTrue(hub.IsRunPositionsSegmentSelected);
        Assert.IsFalse(hub.IsRunStrategiesSegmentSelected);
        Assert.IsFalse(hub.IsRunRecordsSegmentSelected);
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunPositionsSegmentSelected), "视图靠它切换分段内容的可见性");
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunStrategiesSegmentSelected));
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunRecordsSegmentSelected));

        hub.SelectRunSegmentCommand.Execute(RunSegment.Records);

        Assert.IsTrue(hub.IsRunRecordsSegmentSelected);
        Assert.IsFalse(hub.IsRunPositionsSegmentSelected);

        hub.SelectRunSegmentCommand.Execute(RunSegment.Hedges);

        Assert.IsTrue(hub.IsRunHedgesSegmentSelected);
        Assert.IsFalse(hub.IsRunRecordsSegmentSelected);
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunHedgesSegmentSelected), "视图靠它切换对冲组分段的可见性（孤腿横幅的「去处理」也靠它）");

        hub.SelectRunSegmentCommand.Execute(RunSegment.Risk);

        Assert.IsTrue(hub.IsRunRiskSegmentSelected);
        Assert.IsFalse(hub.IsRunRecordsSegmentSelected);
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRunRiskSegmentSelected), "视图靠它切换风控分段的可见性");
        // 各分段的 ViewModel 随分组一次创建（风控与策略共用策略配置）：切分段只切可见性，各分段内的输入与滚动位置保留
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()), Times.Once);
        _factory.Verify(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>()), Times.Once);
        _factory.Verify(factory => factory.Create<TradeHistoryViewModel>(It.IsAny<object[]>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void HedgeGroups_ShouldBeTheSingleCrossEnvironmentInstanceAcrossTabAndEnvironmentSwitches()
    {
        _factory.Setup(factory => factory.Create<HedgeGroupsViewModel>()).Returns(Uninitialized<HedgeGroupsViewModel>);
        // 再次进入策略运行页签会刷新已打开的分组：空实例上的刷新命令会崩溃，所以换成真实的策略配置与只计数的刷新
        UseRealStrategyConfigs();
        UseCountingRefreshes([], []);
        var hub = CreateHub(MarketType.Crypto, BinanceLive, BinanceLive, OkxLive);
        var hedgeGroups = hub.HedgeGroups;
        Assert.IsNotNull(hedgeGroups, "随交易台创建：孤腿横幅在没打开过策略运行页签时也要出得来");

        // 对冲组跨两个环境、不属于任何环境分组：切页签、切环境都不重建（它自己订阅服务事件保持最新）
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        hub.SelectRunGroupCommand.Execute(hub.RunGroups[1]);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        Assert.AreSame(hedgeGroups, hub.HedgeGroups);
        _factory.Verify(factory => factory.Create<HedgeGroupsViewModel>(), Times.Once);
        _factory.Verify(factory => factory.Create<HedgeGroupsViewModel>(It.IsAny<object[]>()), Times.Never,
            "对冲组不绑定某个环境的运行时，不走带运行时参数的创建");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ShowOrphanedHedges_FromAnotherTab_ShouldOpenTheRunTabOnTheHedgeSegment()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceLive, BinanceLive);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);

        hub.ShowOrphanedHedgesCommand.Execute(null);

        Assert.AreEqual(TradingDeskTab.Run, hub.SelectedTab, "横幅在任何页签上都会出现，「去处理」要先把用户带到策略运行页签");
        Assert.AreEqual(RunSegment.Hedges, hub.SelectedRunSegment);
        Assert.IsTrue(hub.IsRunHedgesSegmentSelected);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectRadarSegment_Settings_ShouldOnlySwitchVisibilityAndShareTheRadarViewModel()
    {
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        var radar = hub.Radar;
        var changed = new List<string?>();
        hub.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        hub.SelectRadarSegmentCommand.Execute(RadarSegment.Settings);

        Assert.IsTrue(hub.IsRadarSettingsSegmentSelected);
        Assert.IsFalse(hub.IsOpportunitiesSegmentSelected);
        Assert.IsFalse(hub.IsRadarRecordsSegmentSelected);
        CollectionAssert.Contains(changed, nameof(TradingDeskPageViewModel.IsRadarSettingsSegmentSelected), "视图靠它切换参数分段的可见性");
        Assert.AreSame(radar, hub.Radar, "参数与机会共用同一个雷达 ViewModel，输入的数值与扫描结果都在它上面");
        Assert.IsNull(hub.RadarRecords, "参数分段不创建战绩，也不触发任何加载");
        _factory.Verify(factory => factory.Create<ArbitrageRadarPageViewModel>(), Times.Once);
        _factory.Verify(factory => factory.Create<RadarRecordPageViewModel>(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedWithAsset_ShouldLandOnStrategiesSegmentEvenIfAnotherSegmentWasOpen()
    {
        UseRealStrategyConfigs();
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        hub.SelectRunSegmentCommand.Execute(RunSegment.Records);

        hub.OnNavigatedTo(new AssetNavigationParameter("BTCUSDT", "比特币"), isReactivation: false);

        Assert.AreEqual(RunSegment.Strategies, hub.SelectedRunSegment, "预填的交易对在新建策略表单里，必须落在策略分段，不能停在别的分段让用户找不到");
        Assert.AreEqual("BTCUSDT", hub.StrategyConfig!.NewSymbol);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedWithAsset_OnReactivation_ShouldKeepUsersRunSegment()
    {
        UseRealStrategyConfigs();
        var hub = CreateHub(MarketType.Crypto);
        var parameter = new AssetNavigationParameter("BTCUSDT", "比特币");
        hub.OnNavigatedTo(parameter, isReactivation: false);
        hub.SelectRunSegmentCommand.Execute(RunSegment.Records);

        // 从子页面（如余额明细）GoBack 回来：参数会再传一遍，不能把用户正在看的分段拉回策略
        hub.OnNavigatedTo(parameter, isReactivation: true);

        Assert.AreEqual(RunSegment.Records, hub.SelectedRunSegment);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedWithAsset_ShouldSelectRunTabAndPrefillSymbol()
    {
        UseRealStrategyConfigs();
        var hub = CreateHub(MarketType.Crypto);

        hub.OnNavigatedTo(new AssetNavigationParameter("BTCUSDT", "比特币"), isReactivation: false);

        Assert.AreEqual(TradingDeskTab.Run, hub.SelectedTab);
        Assert.AreEqual("BTCUSDT", hub.StrategyConfig!.NewSymbol);
        Assert.IsTrue(hub.StrategyConfig.IsCreating, "预填的交易对在新建表单里：表单不展开，用户看不到它，「去交易」就像没反应");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedWithAsset_OnReactivation_ShouldKeepUsersTabAndSymbol()
    {
        UseRealStrategyConfigs();
        var hub = CreateHub(MarketType.Crypto);
        var parameter = new AssetNavigationParameter("BTCUSDT", "比特币");
        hub.OnNavigatedTo(parameter, isReactivation: false);
        hub.StrategyConfig!.NewSymbol = "ETHUSDT";
        hub.StrategyConfig.IsCreating = false;
        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);

        // 从子页面（如余额明细）GoBack 回来时，框架会把最初的参数再传一遍
        hub.OnNavigatedTo(parameter, isReactivation: true);

        Assert.AreEqual(TradingDeskTab.Radar, hub.SelectedTab);
        Assert.AreEqual("ETHUSDT", hub.StrategyConfig.NewSymbol);
        Assert.IsFalse(hub.StrategyConfig.IsCreating, "用户已经收起的表单不能被再次展开");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedWithTab_ShouldOpenRequestedTab()
    {
        var hub = CreateHub(MarketType.Crypto);

        // 告警历史的「查看雷达」传的就是页签本身
        hub.OnNavigatedTo(TradingDeskTab.Radar, isReactivation: false);

        Assert.AreEqual(TradingDeskTab.Radar, hub.SelectedTab);
        Assert.IsNotNull(hub.Radar);
        Assert.IsNull(hub.StrategyConfig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigatedFromSidebar_WithoutParameter_ShouldStayOnPortfolio()
    {
        var hub = CreateHub(MarketType.Crypto);

        ((INavigationAware)hub).OnNavigatedTo(null, isReactivation: false);

        Assert.AreEqual(TradingDeskTab.Portfolio, hub.SelectedTab);
        Assert.IsNull(hub.StrategyConfig);
    }

    /// <summary>
    /// 策略运行页签改用真实的策略配置 ViewModel（读取走替身数据服务）：第一次读到「运行中」，之后每次重读都读到「已暂停」，
    /// 用来模拟紧急停止批量暂停了策略。其余子 ViewModel 仍是空实例。
    /// </summary>
    private Mock<TradingDataService> UseRealStrategyConfig(out StrategyConfigViewModel strategyConfig)
    {
        var dataService = StrategyConfigViewModelTest.CreateDataService();
        dataService.SetupSequence(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TradingStrategy { Id = "s1", Symbol = "BTCUSDT", Status = StrategyStatus.Active }])
            .ReturnsAsync([new TradingStrategy { Id = "s1", Symbol = "BTCUSDT", Status = StrategyStatus.Paused }]);
        strategyConfig = StrategyConfigViewModelTest.CreateViewModel(dataService: dataService).ViewModel;
        _disposables.Add(strategyConfig);
        var created = strategyConfig;
        _factory.Setup(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>())).Returns(created);
        return dataService;
    }

    /// <summary>每个分组各取一个真实的策略配置 ViewModel（再次选中分组会重读它的策略列表，空实例上的命令会崩溃）。</summary>
    private Dictionary<TradingEnvironment, StrategyConfigViewModel> UseRealStrategyConfigs()
    {
        var created = new Dictionary<TradingEnvironment, StrategyConfigViewModel>();
        _factory.Setup(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()))
            .Returns<object[]>(arguments =>
            {
                var environment = EnvironmentOf(arguments);
                var viewModel = StrategyConfigViewModelTest.CreateViewModel(environment: environment).ViewModel;
                _disposables.Add(viewModel);
                created[environment] = viewModel;
                return viewModel;
            });
        return created;
    }

    /// <summary>每个分组的监控与成交记录换成只计数的刷新命令，按环境分别累计，验证再次选中只刷新自己的环境。</summary>
    private void UseCountingRefreshes(
        Dictionary<TradingEnvironment, int> monitorRefreshes,
        Dictionary<TradingEnvironment, int> historyRefreshes)
    {
        _factory.Setup(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>()))
            .Returns<object[]>(arguments =>
            {
                var environment = EnvironmentOf(arguments);
                return UseCountingRefresh<TradeMonitorViewModel>(
                    () => monitorRefreshes[environment] = monitorRefreshes.GetValueOrDefault(environment) + 1);
            });
        _factory.Setup(factory => factory.Create<TradeHistoryViewModel>(It.IsAny<object[]>()))
            .Returns<object[]>(arguments =>
            {
                var environment = EnvironmentOf(arguments);
                return UseCountingRefresh<TradeHistoryViewModel>(
                    () => historyRefreshes[environment] = historyRefreshes.GetValueOrDefault(environment) + 1);
            });
    }

    /// <summary>资产总览同样用只计数的刷新命令顶替：从二级页面返回重新激活时会刷新它，空实例执行真实刷新会崩溃。</summary>
    private PortfolioPageViewModel CreatePortfolioWithCountingRefresh()
    {
        var field = typeof(PortfolioPageViewModel).GetField("refreshCommand", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "CommunityToolkit 生成的命令字段名变了，需要同步这里");
        var instance = Uninitialized<PortfolioPageViewModel>();
        field.SetValue(instance, new AsyncRelayCommand(() =>
        {
            _portfolioRefreshes++;
            return Task.CompletedTask;
        }));
        return instance;
    }

    /// <summary>
    /// 空实例上的 RefreshCommand 会去执行真实的刷新逻辑而崩溃；把工具包生成的命令字段换成只计数的命令，
    /// 才能验证交易台确实调用了监控 / 成交记录的刷新（再次选中策略运行页签或某个分组、保存风控）。
    /// </summary>
    private static T UseCountingRefresh<T>(Action onRefresh) where T : class
    {
        var field = typeof(T).GetField("refreshCommand", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "CommunityToolkit 生成的命令字段名变了，需要同步这里");
        var instance = Uninitialized<T>();
        field.SetValue(instance, new AsyncRelayCommand(() =>
        {
            onRefresh();
            return Task.CompletedTask;
        }));
        return instance;
    }

    /// <summary>
    /// 释放链路用的空监控实例：Dispose 会解引用两个依赖字段退订单例事件，空实例上会空引用，
    /// 用最小真实对象把这两个字段填上，让交易台的 Dispose 能走通；其余成员仍不受构造副作用影响。
    /// </summary>
    private static TradeMonitorViewModel UseDisposingMonitor()
    {
        var monitor = Uninitialized<TradeMonitorViewModel>();
        SetMonitorField(monitor, "_marketMonitor", new Mock<MarketMonitor>().Object);
        SetMonitorField(monitor, "_haltState", TradingRuntimeTestKit.CreateHaltState());
        return monitor;
    }

    private static void SetMonitorField(TradeMonitorViewModel monitor, string fieldName, object value)
    {
        var field = typeof(TradeMonitorViewModel).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"TradeMonitorViewModel 的字段 {fieldName} 改名了，需要同步测试");
        field.SetValue(monitor, value);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TradingHaltedChange_ShouldReloadTheStrategyListOnTheSamePage()
    {
        var dataService = UseRealStrategyConfig(out var strategyConfig);
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        Assert.AreEqual(StrategyStatus.Active, strategyConfig.Strategies.Single().Status, "首次加载读到运行中的策略");

        // 紧急停止会批量暂停策略并把停机状态同步到监控 ViewModel
        hub.TradeMonitor!.IsTradingHalted = true;
        await strategyConfig.ReloadStrategiesCommand.ExecutionTask!;

        Assert.AreEqual(StrategyStatus.Paused, strategyConfig.Strategies.Single().Status, "停机后同页的策略列表不能还显示「运行中」");
        dataService.Verify(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void TradeMonitorChangesOtherThanTheHaltState_ShouldNotReloadStrategies()
    {
        var dataService = UseRealStrategyConfig(out _);
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        hub.TradeMonitor!.HaltReason = "手动停机";

        dataService.Verify(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()), Times.Once, "只有停机状态变化才重读，别的属性变化不能让策略列表反复重读");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Dispose_ShouldStopHaltStateChangesFromReloadingStrategies()
    {
        var dataService = UseRealStrategyConfig(out var strategyConfig);
        _factory.Setup(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>())).Returns(UseDisposingMonitor());
        var hub = CreateHub(MarketType.Crypto);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        Assert.AreEqual(StrategyStatus.Active, strategyConfig.Strategies.Single().Status, "首次加载读到运行中的策略");

        hub.Dispose();

        // 释放后的停机状态变化不能再触发已释放策略区的重读：交易台必须先退订停机联动
        hub.TradeMonitor!.IsTradingHalted = true;
        Assert.IsNull(
            strategyConfig.ReloadStrategiesCommand.ExecutionTask,
            "释放后退订停机联动，不能再执行策略区重读");
        dataService.Verify(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SelectTab_RunAgain_ShouldRefreshTheMonitorAndReloadTheStrategyList()
    {
        var dataService = UseRealStrategyConfig(out var strategyConfig);
        var monitorRefreshes = new Dictionary<TradingEnvironment, int>();
        var historyRefreshes = new Dictionary<TradingEnvironment, int>();
        UseCountingRefreshes(monitorRefreshes, historyRefreshes);
        var hub = CreateHub(MarketType.Crypto, BinanceLive);

        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        Assert.AreEqual(0, monitorRefreshes.GetValueOrDefault(BinanceLive), "第一次选中靠各 ViewModel 的构造自行首载，不再额外刷新");

        hub.SelectTabCommand.Execute(TradingDeskTab.Radar);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        await strategyConfig.ReloadStrategiesCommand.ExecutionTask!;

        Assert.AreEqual(1, monitorRefreshes[BinanceLive], "再次选中策略运行页签要刷新交易监控");
        Assert.AreEqual(1, historyRefreshes[BinanceLive], "同时刷新成交记录");
        Assert.AreEqual(StrategyStatus.Paused, strategyConfig.Strategies.Single().Status, "同时重读策略列表，读到后台引擎改过的状态");
        dataService.Verify(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()), Times.Once, "再次选中不重建，表单与未保存的风险设置要保留");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RiskConfigSaved_ShouldRefreshTheMonitorSoTheStatusBarReadsTheNewLimits()
    {
        var dataService = UseRealStrategyConfig(out var strategyConfig);
        dataService.Setup(service => service.SaveRiskConfigAsync(It.IsAny<RiskConfig>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var monitorRefreshes = new Dictionary<TradingEnvironment, int>();
        UseCountingRefreshes(monitorRefreshes, new());
        var hub = CreateHub(MarketType.Crypto, BinanceLive);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);

        await strategyConfig.SaveRiskConfigCommand.ExecuteAsync(null);

        Assert.AreEqual(1, monitorRefreshes[BinanceLive], "监控只在刷新时读风控配置，保存后不刷新，状态条的上限与变色阈值会一直是旧值");
    }

    /// <summary>
    /// 默认环境事件由交易台投递到 UI 线程再处理，测试进程没有 UI 线程消息循环，所以直接调用投递之后的私有处理方法。
    /// </summary>
    private static void ApplyDefaultEnvironmentChange(TradingDeskPageViewModel hub, TradingEnvironment environment)
    {
        var method = typeof(TradingDeskPageViewModel).GetMethod("ApplyDefaultEnvironmentChange", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, "TradingDeskPageViewModel.ApplyDefaultEnvironmentChange 改名了，需要同步这里");
        method.Invoke(hub, [environment]);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DefaultEnvironmentChanged_BeforeTheRunTabWasOpened_ShouldOnlyRelabelWithoutCreatingAnything()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceLive, BinanceLive, OkxLive);

        ApplyDefaultEnvironmentChange(hub, OkxLive);

        Assert.AreEqual("默认 · OKX 实盘合约", hub.CurrentTradingModeText);
        Assert.IsEmpty(hub.RunGroups, "没打开过策略运行页签就没有分组可调整，打开时自然按新的默认环境建立");
        _factory.Verify(factory => factory.Create<StrategyConfigViewModel>(It.IsAny<object[]>()), Times.Never,
            "没打开过策略运行页签就没有东西可重读，也不能为了重读去创建它");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DefaultEnvironmentChanged_AfterTheRunTabWasOpened_ShouldPutTheNewDefaultFirstAndSelectIt()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceLive, BinanceLive, OkxLive);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        var binanceStrategyConfig = hub.StrategyConfig;
        var binanceGroup = hub.RunGroups[0];

        // 用户在「交易所接入」把默认环境改成 OKX：默认环境是默认筛选，回到策略运行页直接看到它
        _environmentService.ApplyDefaultEnvironment(OkxLive);
        ApplyDefaultEnvironmentChange(hub, OkxLive);

        CollectionAssert.AreEqual(
            new[] { OkxLive, BinanceLive },
            hub.RunGroups.Select(group => group.Environment).ToArray());
        Assert.AreEqual(OkxLive, hub.SelectedRunGroup!.Environment);
        Assert.IsTrue(hub.RunGroups[0].IsDefault);
        Assert.IsFalse(binanceGroup.IsDefault);
        Assert.AreEqual("默认 · OKX 实盘合约", hub.CurrentTradingModeText);
        Assert.AreSame(binanceGroup, hub.RunGroups[1], "原默认环境的分组仍在列表里并保留它的 ViewModel，不因为不再是默认而被销毁");
        Assert.AreSame(binanceStrategyConfig, binanceGroup.StrategyConfig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Dispose_ShouldReleaseEveryOpenedGroup()
    {
        var hub = CreateHub(MarketType.Crypto, BinanceLive, BinanceLive, OkxLive);
        UseRealStrategyConfigs();
        _factory.Setup(factory => factory.Create<TradeMonitorViewModel>(It.IsAny<object[]>())).Returns(UseDisposingMonitor);
        hub.SelectTabCommand.Execute(TradingDeskTab.Run);
        hub.SelectRunGroupCommand.Execute(hub.RunGroups[1]);
        var openedGroups = hub.RunGroups.Where(group => group.TradeMonitor is not null).ToList();
        Assert.HasCount(2, openedGroups);

        hub.Dispose();

        // 每个打开过的分组都要退订自己的停机联动：释放后任何一组的停机状态变化都不能再触发重读
        foreach (var group in openedGroups)
        {
            group.TradeMonitor!.IsTradingHalted = true;
            Assert.IsNull(group.StrategyConfig!.ReloadStrategiesCommand.ExecutionTask, $"{group.DisplayName} 释放后不能再执行策略区重读");
        }
    }
}
