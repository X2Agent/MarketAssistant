using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Settings;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.PortfolioWorld;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资产总览页：交易所账户与监控地址两类来源合并估值、基准币种切换与持久化、汇率缺失时不凭空折算，
/// 以及单个来源失败不拖垮整页。监控地址的录入与删除在监控地址二级页，见 WatchAddressPageViewModelTest。
/// </summary>
[TestClass]
public sealed class PortfolioPageViewModelTest
{
    private PortfolioWorld _world = null!;
    private Mock<IUserSettingService> _settings = null!;

    [TestInitialize]
    public void Setup()
    {
        _world = new PortfolioWorld(TradingMode.LiveSpot);
        _world.StubFx(7.2m);

        _settings = new Mock<IUserSettingService>();
        _settings.SetupGet(service => service.CurrentSetting).Returns(_world.Setting);
        _settings.Setup(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()))
            .Callback<Action<UserSetting>>(mutate => mutate(_world.Setting));
    }

    [TestCleanup]
    public void Cleanup() => _world.Dispose();

    /// <summary>构造时页面会自行发起首次加载；等它落定后再断言，避免与测试里的显式操作交错。</summary>
    private async Task<PortfolioPageViewModel> CreateAsync()
    {
        var viewModel = new PortfolioPageViewModel(
            _world.Service,
            _settings.Object,
            NullLogger<PortfolioPageViewModel>.Instance);
        Assert.IsTrue(
            await TestWait.WaitUntilAsync(() => viewModel.State is not (LoadState.Idle or LoadState.Loading), TimeSpan.FromSeconds(10)),
            "页面首次加载没有落定");

        return viewModel;
    }

    /// <summary>
    /// 一份混合资产：实盘交易所账户里 0.5 个 BTC（价格取账户自带估值，6 万美元），
    /// 加一个以太坊监控地址上的 5 个 ETH（币安行情 2000 美元），合计 4 万美元。
    /// </summary>
    private async Task SeedMixedHoldingsAsync()
    {
        _world.StubExchangeAccount(("BTC", 0.5m, 0m, 30_000m));
        _world.StubBinanceTickers(("ETHUSDT", 2000m));
        _world.Hosts[EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 5m);
        await _world.Store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", EvmHolder), "冷钱包");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithoutAnySource_ShouldBeReadyWithGuideAndExchangeSkipped()
    {
        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State);
        Assert.IsTrue(viewModel.ShowContent, "没有任何持仓也要显示内容区与空态引导");
        Assert.IsTrue(viewModel.ShowEmptyGuide);
        Assert.IsFalse(viewModel.HasHoldings);
        Assert.AreEqual("¥0.00", viewModel.TotalText);
        Assert.AreEqual(string.Empty, viewModel.FxErrorText);
        var exchange = viewModel.Sources.Single();
        Assert.AreEqual("未参与", exchange.StateText, "没有配置交易所密钥时交易所不参与");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithMixedHoldings_ShouldMergeIntoBaseCurrencyAndSortByValue()
    {
        await SeedMixedHoldingsAsync();

        var viewModel = await CreateAsync();

        Assert.AreEqual("¥288,000.00", viewModel.TotalText, "(30,000 + 10,000) 美元 × 7.2");
        Assert.AreEqual(string.Empty, viewModel.SubtotalText, "全是美元资产且总额可折算时，不再重复列小计");
        Assert.Contains("1 USD = 7.2000 CNY", viewModel.FxText);
        Assert.Contains("已估值 2 项", viewModel.SummaryCaption);
        CollectionAssert.AreEqual(new[] { "BTC", "ETH" }, viewModel.Holdings.Select(row => row.Name).ToArray());
        Assert.AreEqual("75.0%", viewModel.Holdings[0].ShareText);
        Assert.AreEqual("≈ ¥216,000.00", viewModel.Holdings[0].BaseValueText);

        Assert.HasCount(2, viewModel.Allocations);
        Assert.AreEqual("交易所", viewModel.Allocations[0].Name);
        Assert.AreEqual("¥216,000.00", viewModel.Allocations[0].ValueText);
        Assert.AreEqual("75.0%", viewModel.Allocations[0].ShareText);
        Assert.AreEqual("链上", viewModel.Allocations[1].Name);
        Assert.AreEqual("¥72,000.00", viewModel.Allocations[1].ValueText);

        var exchange = viewModel.Sources.Single(source => source.KindText == "交易所");
        Assert.AreEqual("¥216,000.00", exchange.ValueText);
        Assert.AreEqual("1 个币种", exchange.Message);
        var watched = viewModel.Sources.Single(source => source.KindText == "监控地址");
        Assert.AreEqual("¥72,000.00", watched.ValueText);
        Assert.AreEqual("1 项资产", watched.Message);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SelectBaseCurrency_ShouldPersistAndRecomputeWithoutNewRequests()
    {
        await SeedMixedHoldingsAsync();
        var viewModel = await CreateAsync();
        var requestsBefore = _world.Http.RequestUrls.Count;

        viewModel.SelectBaseCurrencyCommand.Execute(PortfolioCurrency.Usd);

        Assert.AreEqual(PortfolioCurrency.Usd, _world.Setting.Portfolio.BaseCurrency, "基准币种要写进用户设置");
        Assert.IsTrue(viewModel.IsUsdBase);
        Assert.IsFalse(viewModel.IsCnyBase);
        Assert.AreEqual("$40,000.00", viewModel.TotalText);
        Assert.AreEqual(string.Empty, viewModel.FxText, "资产本来就是美元，美元基准不需要折算");
        Assert.AreEqual(string.Empty, viewModel.Holdings.Single(row => row.Name == "BTC").BaseValueText);
        Assert.AreEqual("75.0%", viewModel.Allocations[0].ShareText);
        Assert.HasCount(requestsBefore, _world.Http.RequestUrls, "切换币种只重新折算，不重新请求网络");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithSavedUsdBase_ShouldStartInUsd()
    {
        _world.Setting.Portfolio.BaseCurrency = PortfolioCurrency.Usd;
        await SeedMixedHoldingsAsync();

        var viewModel = await CreateAsync();

        Assert.IsTrue(viewModel.IsUsdBase);
        Assert.AreEqual("$40,000.00", viewModel.TotalText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WhenFxUnavailable_ShouldShowUsdSubtotalInsteadOfCnyTotal()
    {
        _world.Hosts[FxHost] = _ => BadGateway();
        await SeedMixedHoldingsAsync();

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State, "汇率缺失只影响折算，不让整页失败");
        Assert.AreEqual("—", viewModel.TotalText);
        Assert.StartsWith("汇率获取失败", viewModel.FxErrorText);
        Assert.AreEqual("美元资产 $40,000.00", viewModel.SubtotalText);
        Assert.AreEqual(string.Empty, viewModel.FxText);
        Assert.IsFalse(viewModel.HasAllocations, "没有汇率就不给品类占比");
        CollectionAssert.AreEqual(new[] { "BTC", "ETH" }, viewModel.Holdings.Select(row => row.Name).ToArray());
        Assert.AreEqual(string.Empty, viewModel.Holdings.Single(row => row.Name == "BTC").ShareText);
        Assert.AreEqual(string.Empty, viewModel.Holdings.Single(row => row.Name == "BTC").BaseValueText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WhenFxUnavailableButBaseIsUsd_ShouldStillShowTheTotal()
    {
        _world.Setting.Portfolio.BaseCurrency = PortfolioCurrency.Usd;
        _world.Hosts[FxHost] = _ => BadGateway();
        await SeedMixedHoldingsAsync();

        var viewModel = await CreateAsync();

        Assert.AreEqual("$40,000.00", viewModel.TotalText, "资产按美元计价，美元基准不依赖汇率");
        Assert.AreEqual(string.Empty, viewModel.FxErrorText);
        Assert.IsTrue(viewModel.HasAllocations);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithUnpricedHolding_ShouldListItSeparatelyAndLeaveItOutOfTotal()
    {
        _world.StubExchangeAccount(("BTC", 1m, 0m, 60_000m), ("NOSUCHCOIN", 5m, 0m, 0m));
        _world.StubBinanceTickers(("BTCUSDT", 60000m));

        var viewModel = await CreateAsync();

        Assert.AreEqual("¥432,000.00", viewModel.TotalText);
        Assert.IsTrue(viewModel.HasUnvaluedHoldings);
        var unvalued = viewModel.UnvaluedHoldings.Single();
        Assert.AreEqual("NOSUCHCOIN", unvalued.Name);
        Assert.Contains("没有该币种的 USDT 交易对", unvalued.UnvaluedReason);
        Assert.Contains("1 项未估值", viewModel.SummaryCaption);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task WatchAddressFailure_ShouldOnlyMarkThatSourceFailedAndKeepOtherSources()
    {
        _world.StubExchangeAccount(("BTC", 1m, 0m, 60_000m));
        await _world.Store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", EvmHolder), null);
        _world.Hosts[EthereumRpcHost] = _ => BadGateway();

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State, "单个地址读取失败不能让整页失败");
        Assert.IsTrue(viewModel.Sources.Single(source => source.KindText == "监控地址").IsFailed);
        Assert.AreEqual("¥432,000.00", viewModel.TotalText, "其余来源照常估值");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ConfiguredCredential_ShouldExposeItsSourceInTheList()
    {
        _world.StubHyperliquidAccount(free: 5_000m);
        var viewModel = await CreateAsync();

        var row = viewModel.Sources.Single(source => source.Name == "Hyperliquid 实盘永续");
        Assert.AreEqual("已读取", row.StateText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task WithoutCredential_ShouldNotListHyperliquid()
    {
        var viewModel = await CreateAsync();

        Assert.IsFalse(viewModel.Sources.Any(source => source.Name.StartsWith("Hyperliquid")));
    }
}
