using System.Reflection;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利雷达页 ViewModel 的参数提示：参数立即写入用户设置；展示的结果还是改参数之前扫描的，
/// 雷达在运行时提示「下一次扫描生效」，雷达关闭时不承诺下一次扫描；新结果到达后提示消失、摘要换成新参数。
/// 扫描器用固定快照替身，设置服务把写入落到内存里的设置对象上；
/// 结果推送经 UI 线程投递，测试进程没有 UI 线程消息循环，所以新结果到达直接调用投递之后的私有 Apply。
/// 资金费类机会行的对冲入口：行的顺序与可执行性取决于已配置的交易环境；开仓结果按「成功 / 用户拒绝 / 预检拒绝 / 开仓未完成」分别反馈。
/// 对冲服务是方法可替换的类替身，只验证页面如何把结果呈现给用户，开仓链路本身在对冲服务的测试里。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class ArbitrageRadarPageViewModelTest
{
    private static readonly RadarSnapshot FixedSnapshot = new()
    {
        UpdatedAt = DateTimeOffset.UtcNow,
        Symbols = ["BTC"],
        Opportunities = [],
        Stablecoins = [],
        Sources = [new RadarSourceStatus("Binance 合约", null)]
    };

    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.LiveFutures);
    private static readonly TradingEnvironment BinanceFuturesTestnet = new(TradingVenue.Binance, TradingMode.FuturesTestnet);
    private static readonly TradingEnvironment OkxFutures = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment OkxFuturesTestnet = new(TradingVenue.Okx, TradingMode.FuturesTestnet);

    private sealed class FixedScanner : IArbitrageRadarScanner
    {
        public Task<RadarSnapshot> ScanAsync(ArbitrageRadarSetting settings, CancellationToken cancellationToken = default) =>
            Task.FromResult(FixedSnapshot);
    }

    private sealed class Harness : IDisposable
    {
        private readonly TemporaryDirectory _directory = new();

        public Harness(bool enabled, params TradingEnvironment[] configuredEnvironments)
        {
            var runtimes = new Mock<TradingRuntimes>();
            runtimes.SetupGet(r => r.ConfiguredEnvironments).Returns(configuredEnvironments);
            Planner = new HedgePlanner(runtimes.Object);
            HedgeService = new Mock<HedgeGroupService>(
                null!, runtimes.Object, null!, null!, null!, Mock.Of<IUserSettingService>(),
                Mock.Of<IAlertCenterService>(), Mock.Of<IAlertGate>(), NullLoggerFactory.Instance, null!);

            Setting.ArbitrageRadar.Enabled = enabled;
            SettingService.SetupGet(service => service.CurrentSetting).Returns(Setting);
            SettingService.Setup(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()))
                .Callback<Action<UserSetting>>(mutate => mutate(Setting));

            Service = new ArbitrageRadarService(
                new FixedScanner(),
                SettingService.Object,
                Mock.Of<IAlertCenterService>(),
                new RadarRecordService(
                    NullLogger<RadarRecordService>.Instance,
                    new FakeSettledFundingSource(),
                    Path.Combine(_directory.Path, "market.db")),
                NullLogger<ArbitrageRadarService>.Instance);
        }

        public UserSetting Setting { get; } = new();

        public Mock<IUserSettingService> SettingService { get; } = new();

        public ArbitrageRadarService Service { get; }

        public HedgePlanner Planner { get; }

        public Mock<HedgeGroupService> HedgeService { get; }

        public Mock<IDialogService> Dialog { get; } = new();

        public Mock<INotificationService> Notifications { get; } = new();

        /// <summary>先扫描一次，让雷达服务手里有最近结果，页面 ViewModel 构造时就能展示它。</summary>
        public async Task<ArbitrageRadarPageViewModel> CreateViewModelWithResultAsync()
        {
            await Service.RefreshAsync();
            return new ArbitrageRadarPageViewModel(
                Service,
                SettingService.Object,
                Planner,
                HedgeService.Object,
                Dialog.Object,
                Notifications.Object,
                NullLogger<ArbitrageRadarPageViewModel>.Instance);
        }

        public void Dispose()
        {
            Service.Dispose();
            _directory.Dispose();
        }
    }

    private static void ApplyNewResult(ArbitrageRadarPageViewModel viewModel, RadarSnapshot? snapshot = null)
    {
        var apply = typeof(ArbitrageRadarPageViewModel)
            .GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(RadarSnapshot)]);
        Assert.IsNotNull(apply, "ArbitrageRadarPageViewModel.Apply 改名或改签名了，需要同步这里");
        apply.Invoke(viewModel, [snapshot ?? FixedSnapshot]);
    }

    private static RadarSnapshot SnapshotOf(
        IReadOnlyList<ArbitrageOpportunity> opportunities, IReadOnlyList<ArbitrageOpportunity>? alternatives = null) => new()
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Symbols = ["BTC", "ETH"],
            Opportunities = opportunities,
            ExecutableAlternatives = alternatives ?? [],
            Stablecoins = [],
            Sources = [new RadarSourceStatus("Binance 合约", null)]
        };

    /// <summary>空 Hyperliquid / 多 Binance 的 BTC：测试里 Hyperliquid 没有配置，所以是只能观察的理论最优。</summary>
    private static ArbitrageOpportunity BtcTheoretical() => RadarTestData.FundingSpread("BTC", 60m);

    /// <summary>空 OKX / 多 Binance 的 BTC：按已配置场所算出的可执行替代。</summary>
    private static ArbitrageOpportunity BtcAlternative() => RadarTestData.FundingSpread(
        "BTC", 35m, new OpportunityLeg("OKX", "BTC-USDT-SWAP"), new OpportunityLeg("Binance", "BTCUSDT"));

    private static ArbitrageOpportunity EthBinanceOkx() => RadarTestData.FundingSpread(
        "ETH", 40m, new OpportunityLeg("Binance", "ETHUSDT"), new OpportunityLeg("OKX", "ETH-USDT-SWAP"));

    /// <summary>展示一条能直接对冲的资金费行（币安 / OKX 的 ETH 价差）并返回它。</summary>
    private static ArbitrageOpportunityRow ShowTheEthRow(ArbitrageRadarPageViewModel viewModel)
    {
        ApplyNewResult(viewModel, SnapshotOf([EthBinanceOkx()]));
        return viewModel.FundingOpportunities.Single();
    }

    private static void SetupOpenResult(Harness harness, HedgeOpenResult result) =>
        harness.HedgeService
            .Setup(service => service.OpenAsync(It.IsAny<HedgePlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [TestMethod]
    public async Task Construct_WithAnExistingResult_ShouldSummarizeTheCurrentParametersWithoutAChangedHint()
    {
        using var harness = new Harness(enabled: true);

        using var viewModel = await harness.CreateViewModelWithResultAsync();

        Assert.IsTrue(viewModel.HasSnapshot);
        StringAssert.Contains(viewModel.ScanParametersText, "杠杆 2 倍");
        StringAssert.Contains(viewModel.ScanParametersText, "永续 5.5 / 现货 10 bps");
        Assert.IsFalse(viewModel.ParametersChangedSinceScan, "构造时把设置读进各属性不算用户改了参数");
        Assert.IsFalse(viewModel.ShowParametersChangedHint);
    }

    [TestMethod]
    public async Task ChangingAParameter_WhileTheRadarIsOn_ShouldPersistItAndShowTheChangedHint()
    {
        using var harness = new Harness(enabled: true);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        viewModel.Leverage = 3;

        Assert.AreEqual(3m, harness.Setting.ArbitrageRadar.Leverage, "参数立即写入用户设置，没有保存按钮");
        Assert.IsTrue(viewModel.ShowParametersChangedHint);
        CollectionAssert.Contains(changed, nameof(ArbitrageRadarPageViewModel.ShowParametersChangedHint), "视图靠它显示「参数已修改，下一次扫描生效」");
        StringAssert.Contains(viewModel.ScanParametersText, "杠杆 2 倍", "摘要说的是当前展示的结果按哪组参数算的，改参数不能让它变");
    }

    [TestMethod]
    public async Task ChangingAParameter_WhileTheRadarIsOff_ShouldNotPromiseANextScan()
    {
        using var harness = new Harness(enabled: false);
        using var viewModel = await harness.CreateViewModelWithResultAsync();

        viewModel.CapitalUsd = 20_000m;

        Assert.AreEqual(20_000m, harness.Setting.ArbitrageRadar.CapitalUsd);
        Assert.IsTrue(viewModel.ParametersChangedSinceScan);
        Assert.IsFalse(viewModel.ShowParametersChangedHint, "雷达关闭时没有下一次扫描，不能提示「下一次扫描生效」");
    }

    [TestMethod]
    public async Task ToggleAlerts_ShouldCountAsAChangedParameterBecauseItAlsoTakesEffectOnTheNextScan()
    {
        using var harness = new Harness(enabled: true);
        using var viewModel = await harness.CreateViewModelWithResultAsync();

        viewModel.ToggleAlertsCommand.Execute(null);

        Assert.IsFalse(harness.Setting.ArbitrageRadar.AlertsEnabled);
        Assert.IsTrue(viewModel.ShowParametersChangedHint);
    }

    [TestMethod]
    public async Task ANewResult_ShouldClearTheChangedHintAndSummarizeTheNewParameters()
    {
        using var harness = new Harness(enabled: true);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        viewModel.Leverage = 3;
        Assert.IsTrue(viewModel.ShowParametersChangedHint);

        ApplyNewResult(viewModel);

        Assert.IsFalse(viewModel.ShowParametersChangedHint, "新结果是改参数之后扫描的，提示该消失");
        StringAssert.Contains(viewModel.ScanParametersText, "杠杆 3 倍", "摘要换成新参数");
    }

    [TestMethod]
    public async Task ANewResult_ShouldPlaceEachExecutableAlternativeRightAfterItsTheoreticalRow()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        var theoretical = BtcTheoretical();
        var other = EthBinanceOkx();
        var alternative = BtcAlternative();

        ApplyNewResult(viewModel, SnapshotOf([theoretical, other], [alternative]));

        Assert.AreSequenceEqual(
            [(theoretical.Key, false), (alternative.Key, true), (other.Key, false)],
            viewModel.FundingOpportunities.Select(row => (row.Opportunity.Key, row.IsAlternative)).ToList());
        Assert.IsTrue(viewModel.HasFundingOpportunities);
    }

    [TestMethod]
    public async Task ANewResult_WhenAnAlternativeHasNoTheoreticalRow_ShouldStillShowItAtTheEnd()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        var other = EthBinanceOkx();
        var alternative = BtcAlternative();

        ApplyNewResult(viewModel, SnapshotOf([other], [alternative]));

        Assert.AreSequenceEqual(
            [(other.Key, false), (alternative.Key, true)],
            viewModel.FundingOpportunities.Select(row => (row.Opportunity.Key, row.IsAlternative)).ToList());
    }

    [TestMethod]
    public async Task ANewResult_ShouldOfferTheHedgeOnlyWhereTheConfiguredEnvironmentsAllowIt()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();

        ApplyNewResult(viewModel, SnapshotOf([BtcTheoretical()], [BtcAlternative()]));

        var theoretical = viewModel.FundingOpportunities[0];
        Assert.IsTrue(theoretical.ObserveOnly, "Hyperliquid 没有配置，理论最优对只能观察");
        Assert.IsFalse(theoretical.CanHedgeLive);
        StringAssert.Contains(theoretical.ObserveOnlyText, "Hyperliquid");

        var alternative = viewModel.FundingOpportunities[1];
        Assert.IsFalse(alternative.ObserveOnly);
        Assert.IsTrue(alternative.CanHedgeLive);
        Assert.IsFalse(alternative.CanHedgeTest, "没有配置测试环境时不出测试按钮");
        Assert.IsNull(alternative.TestOption);
    }

    [TestMethod]
    public async Task ANewResult_WhenLiveAndTestEnvironmentsAreBothConfigured_ShouldOfferBothButtonsWithoutMixingThem()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures, BinanceFuturesTestnet, OkxFuturesTestnet);
        using var viewModel = await harness.CreateViewModelWithResultAsync();

        var row = ShowTheEthRow(viewModel);

        Assert.IsTrue(row.CanHedgeLive);
        Assert.IsTrue(row.CanHedgeTest);
        StringAssert.Contains(row.LiveToolTip, "OKX 实盘合约（做多）");
        StringAssert.Contains(row.TestToolTip, "OKX 模拟合约（做多）");
        Assert.IsFalse(row.ObserveOnly);
    }

    [TestMethod]
    public async Task OpenHedge_ShouldHandTheChosenOptionsPlanToTheHedgeService()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures, BinanceFuturesTestnet, OkxFuturesTestnet);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        SetupOpenResult(harness, HedgeOpenResult.Declined("已取消"));
        var row = ShowTheEthRow(viewModel);

        await row.OpenHedgeCommand.ExecuteAsync(row.TestOption);

        harness.HedgeService.Verify(
            service => service.OpenAsync(row.TestOption!.Plan, It.IsAny<CancellationToken>()), Times.Once);
        harness.HedgeService.Verify(
            service => service.OpenAsync(row.LiveOption!.Plan, It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task OpenHedge_WhenTheGroupWasOpened_ShouldOnlyShowASuccessNotification()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        SetupOpenResult(harness, new HedgeOpenResult(true, null, "对冲组已开仓：ETH"));
        var row = ShowTheEthRow(viewModel);

        await row.OpenHedgeCommand.ExecuteAsync(row.LiveOption);

        harness.Notifications.Verify(service => service.ShowSuccess("对冲组已开仓：ETH", It.IsAny<int>()), Times.Once);
        harness.Dialog.Verify(
            service => service.ShowMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task OpenHedge_WhenTheUserDeclines_ShouldOnlyShowAnInfoNotification()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        SetupOpenResult(harness, HedgeOpenResult.Declined("已取消：未批准对冲开仓"));
        var row = ShowTheEthRow(viewModel);

        await row.OpenHedgeCommand.ExecuteAsync(row.LiveOption);

        harness.Notifications.Verify(service => service.ShowInfo("已取消：未批准对冲开仓", It.IsAny<int>()), Times.Once);
        harness.Notifications.Verify(service => service.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        harness.Dialog.Verify(
            service => service.ShowMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task OpenHedge_WhenThePreflightRejects_ShouldExplainTheReasonInADialog()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        SetupOpenResult(harness, HedgeOpenResult.Rejected("可用保证金不足"));
        var row = ShowTheEthRow(viewModel);

        await row.OpenHedgeCommand.ExecuteAsync(row.LiveOption);

        harness.Dialog.Verify(service => service.ShowMessageAsync("没有开对冲组", "可用保证金不足", It.IsAny<string>()), Times.Once);
        harness.Notifications.Verify(service => service.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [TestMethod]
    public async Task OpenHedge_WhenOrdersWereSentButTheOpenDidNotComplete_ShouldSayTheOpenIsIncomplete()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        var group = new HedgeGroup
        {
            Id = "group-1",
            Kind = HedgeKind.FundingSpread,
            BaseAsset = "ETH",
            NotionalUsd = 2_000m,
            OpenedAt = DateTimeOffset.UtcNow
        };
        SetupOpenResult(harness, new HedgeOpenResult(false, group, "第二腿被拒绝，第一腿已回滚"));
        var row = ShowTheEthRow(viewModel);

        await row.OpenHedgeCommand.ExecuteAsync(row.LiveOption);

        harness.Dialog.Verify(
            service => service.ShowMessageAsync("对冲开仓未完成", "第二腿被拒绝，第一腿已回滚", It.IsAny<string>()), Times.Once);
    }

    [TestMethod]
    public async Task OpenHedge_WhileTheOpenIsInProgress_ShouldDisableTheRowButtonsUntilItFinishes()
    {
        using var harness = new Harness(enabled: true, BinanceFutures, OkxFutures);
        using var viewModel = await harness.CreateViewModelWithResultAsync();
        var release = new TaskCompletionSource<HedgeOpenResult>();
        harness.HedgeService
            .Setup(service => service.OpenAsync(It.IsAny<HedgePlan>(), It.IsAny<CancellationToken>()))
            .Returns(release.Task);
        var row = ShowTheEthRow(viewModel);

        var opening = row.OpenHedgeCommand.ExecuteAsync(row.LiveOption);

        Assert.IsFalse(row.CanClickHedge, "预检、批准、下单期间不能再点，否则会弹出第二个确认框");

        release.SetResult(HedgeOpenResult.Declined("已取消"));
        await opening;

        Assert.IsTrue(row.CanClickHedge);
    }
}
