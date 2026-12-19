using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Moq;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资产总览服务：资产只来自交易所账户与监控地址；录入入口只校验一次并规范化；
/// 读取时交易所只读（虚拟资金与未配置凭证不参与）、监控地址逐项隔离；汇率缺失只让需要折算的总额缺席。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PortfolioServiceTest
{
    #region 录入校验

    [TestMethod]
    public async Task AddWatchAddress_ValidatesAddressAndNormalizesLabel()
    {
        using var world = new PortfolioWorld();

        var labeled = await world.Service.AddWatchAddressAsync("ETH", PortfolioWorld.EvmHolder.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal), "  冷钱包 ");
        var blankLabel = await world.Service.AddWatchAddressAsync("solana", PortfolioWorld.SolanaHolder, "   ");

        Assert.AreEqual("冷钱包", labeled.Label);
        Assert.AreEqual(PortfolioWorld.EvmHolder, labeled.Address.Address);
        Assert.IsNull(blankLabel.Label);
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.Service.AddWatchAddressAsync("ethereum", "0x1234", null));
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, null));
    }

    #endregion

    #region 交易所只读

    [TestMethod]
    public async Task GetSnapshot_DemoMode_ExchangeIsSkippedAndNeverQueried()
    {
        // 只配了 Demo 凭证：虚拟资金不计入净值，也不该发出任何账户请求
        using var world = new PortfolioWorld(TradingMode.SpotDemo);
        world.Credentials.Setup(store => store.IsConfigured(It.IsAny<TradingVenue>(), TradingMode.SpotDemo)).Returns(true);
        world.Credentials.Setup(store => store.IsConfigured(It.IsAny<TradingVenue>(), TradingMode.FuturesTestnet)).Returns(true);
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchange = snapshot.Sources.Single(source => source.Kind == PortfolioSourceKind.Exchange);
        Assert.AreEqual(PortfolioSourceState.Skipped, exchange.State);
        Assert.Contains("实盘", exchange.Message!);
        Assert.IsEmpty(snapshot.Holdings);
        world.Exchange.Verify(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task GetSnapshot_LiveModeWithoutCredentials_ExchangeIsSkippedWithReason()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.Credentials.Setup(store => store.IsConfigured(It.IsAny<TradingVenue>(), It.IsAny<TradingMode>())).Returns(false);
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchange = snapshot.Sources.Single(source => source.Kind == PortfolioSourceKind.Exchange);
        Assert.AreEqual(PortfolioSourceState.Skipped, exchange.State);
        Assert.Contains("未配置", exchange.Message!);
        world.Exchange.Verify(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task GetSnapshot_LiveMode_BalancesAreValuedByTheSharedValuer()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.StubExchangeAccount(("BTC", 0.4m, 0.1m, 33_500m), ("USDT", 100m, 0m, 100m), ("ldbnb", 2m, 0m, 0m));
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchange = snapshot.Sources.Single(source => source.Kind == PortfolioSourceKind.Exchange);
        Assert.AreEqual(PortfolioSourceState.Ok, exchange.State);
        var byKey = snapshot.Holdings.ToDictionary(holding => holding.AssetKey);
        Assert.AreEqual((0.5m, 67_000m), (byKey["BTC"].Quantity, byKey["BTC"].Price), "可用 + 冻结；价格 = 账户估值 / 数量");
        Assert.AreEqual(1m, byKey["USDT"].Price, "USDT 按 1 美元计");
        Assert.IsNull(byKey["LDBNB"].Price, "没有 USDT 交易对的资产显示为未估值，而不是被丢掉或估成 0");
        Assert.IsTrue(snapshot.Holdings.All(holding => holding.Category == PortfolioCategory.CryptoExchange));
        Assert.AreEqual(33_600m, snapshot.TotalUsd);
    }

    [TestMethod]
    public async Task GetSnapshot_ExchangeFailure_IsReportedWhileOtherSourcesStillRead()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.Credentials.Setup(store => store.IsConfigured(TradingVenue.Binance, TradingMode.LiveSpot)).Returns(true);
        world.Exchange.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("币安接口暂时不可用"));
        world.Hosts[PortfolioWorld.EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 2m);
        world.StubBinanceTickers(("ETHUSDT", 3_500m));
        world.StubFx(7m);
        await world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, null);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchange = snapshot.Sources.Single(source => source.Kind == PortfolioSourceKind.Exchange);
        Assert.AreEqual(PortfolioSourceState.Failed, exchange.State);
        Assert.Contains("币安接口暂时不可用", exchange.Message!);
        Assert.AreEqual(7_000m, snapshot.TotalUsd);
    }

    [TestMethod]
    public async Task GetSnapshot_TwoVenuesWithLiveCredentials_EachBecomesItsOwnSource()
    {
        // 资产是"我有哪些钱"，与"现在往哪下单"无关：两个场所都配了实盘凭证时都要读
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.StubExchangeAccount(("BTC", 0.5m, 0m, 33_500m));

        var okx = new Mock<IExchangeClient>();
        world.ExchangeClients[new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures)] = okx.Object;
        okx.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [new ExchangeBalance { Asset = "ETH", Free = 2m, Locked = 0m }]
            });
        world.Credentials.Setup(store => store.IsConfigured(TradingVenue.Okx, TradingMode.LiveFutures)).Returns(true);

        world.StubBinanceTickers(("ETHUSDT", 3_500m));
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchanges = snapshot.Sources.Where(source => source.Kind == PortfolioSourceKind.Exchange).ToList();
        Assert.HasCount(2, exchanges, "每个已配置的实盘账户一条来源");
        CollectionAssert.AreEquivalent(
            new[] { "Binance 实盘现货", "OKX 实盘合约" },
            exchanges.Select(source => source.Name).ToArray());
        Assert.IsTrue(exchanges.All(source => source.State == PortfolioSourceState.Ok));
        Assert.AreEqual(40_500m, snapshot.TotalUsd, "33,500（币安 BTC）+ 7,000（OKX ETH）");
    }

    [TestMethod]
    public async Task GetSnapshot_OneVenueFailing_DoesNotHideTheOther()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.StubExchangeAccount(("BTC", 0.5m, 0m, 33_500m));

        var okx = new Mock<IExchangeClient>();
        world.ExchangeClients[new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures)] = okx.Object;
        okx.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("OKX 鉴权失败"));
        world.Credentials.Setup(store => store.IsConfigured(TradingVenue.Okx, TradingMode.LiveFutures)).Returns(true);

        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var exchanges = snapshot.Sources.Where(source => source.Kind == PortfolioSourceKind.Exchange).ToList();
        Assert.HasCount(2, exchanges);
        Assert.AreEqual(PortfolioSourceState.Ok, exchanges.Single(source => source.Name.StartsWith("Binance")).State);
        var failed = exchanges.Single(source => source.Name.StartsWith("OKX"));
        Assert.AreEqual(PortfolioSourceState.Failed, failed.State);
        Assert.Contains("OKX 鉴权失败", failed.Message!);
        Assert.AreEqual(33_500m, snapshot.TotalUsd, "失败的那个账户不影响另一个");
    }

    #endregion

    #region 监控地址

    [TestMethod]
    public async Task GetSnapshot_ExchangeAndWatchAddress_AreTheOnlySourcesAndKeepTheirCategories()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.StubExchangeAccount(("BTC", 0.5m, 0m, 33_500m));
        world.Hosts[PortfolioWorld.EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 2m);
        world.StubBinanceTickers(("ETHUSDT", 3_500m));
        world.StubFx(7m);
        await world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, "冷钱包");

        var snapshot = await world.Service.GetSnapshotAsync();

        CollectionAssert.AreEquivalent(
            new[] { PortfolioSourceKind.Exchange, PortfolioSourceKind.WatchAddress },
            snapshot.Sources.Select(source => source.Kind).ToArray());
        var byKey = snapshot.Holdings.ToDictionary(holding => holding.AssetKey);
        Assert.AreEqual(PortfolioCategory.CryptoExchange, byKey["BTC"].Category);
        Assert.AreEqual(PortfolioCategory.OnChain, byKey["ETH"].Category);
        Assert.AreEqual(40_500m, snapshot.TotalUsd, "交易所 33,500 + 链上 7,000");
    }

    [TestMethod]
    public async Task GetSnapshot_WatchAddressFailure_IsIsolatedPerAddress()
    {
        using var world = new PortfolioWorld();
        world.Hosts[PortfolioWorld.EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 2m);
        world.Hosts[PortfolioWorld.SolanaRpcHost] = _ => StubHttpHandler.Json("{}", System.Net.HttpStatusCode.TooManyRequests);
        world.StubBinanceTickers(("ETHUSDT", 3_500m));
        world.StubFx(7m);
        var ethereum = await world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, "冷钱包");
        var solana = await world.Service.AddWatchAddressAsync("solana", PortfolioWorld.SolanaHolder, null);

        var snapshot = await world.Service.GetSnapshotAsync();

        var okStatus = snapshot.Sources.Single(source => source.WatchAddressId == ethereum.Id);
        var failedStatus = snapshot.Sources.Single(source => source.WatchAddressId == solana.Id);
        Assert.AreEqual(PortfolioSourceState.Ok, okStatus.State);
        Assert.Contains("冷钱包", okStatus.Name);
        Assert.AreEqual(PortfolioSourceState.Failed, failedStatus.State);
        Assert.IsNotNull(failedStatus.Message);
        var eth = snapshot.Holdings.Single(holding => holding.AssetKey == "ETH");
        Assert.AreEqual((2m, 3_500m, PortfolioCategory.OnChain), (eth.Quantity, eth.Price, eth.Category));
    }

    [TestMethod]
    public async Task GetSnapshot_FavoritedChainTokens_AreQueriedOnTheirChainsEvmAddresses()
    {
        using var world = new PortfolioWorld();
        world.Hosts[PortfolioWorld.EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 0m, new Dictionary<string, (decimal, int)>
        {
            [PepeAddress] = (5_000_000m, 18)
        });
        world.StubDexPools(("ethereum", PepeAddress, PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000004", 5_000_000m)));
        world.StubFx(7m);
        world.FavoriteAssets.AddRange([
            new FavoriteAsset { Code = "BTCUSDT" },
            new FavoriteAsset { Code = PepeKey },
            new FavoriteAsset { Code = "bsc:0x25d887ce7a35172c62febfd67a1856f20faebb00" }
        ]);
        await world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, null);

        var snapshot = await world.Service.GetSnapshotAsync();

        var pepe = snapshot.Holdings.Single(holding => holding.AssetKey == PepeKey);
        Assert.AreEqual((5_000_000m, 20m, PortfolioCategory.OnChain), (pepe.Quantity, pepe.Value, pepe.Category));
        var evmBody = world.Http.RequestBodies.Single(body => body.Contains("eth_getBalance", StringComparison.Ordinal));
        Assert.DoesNotContain("25d887ce7a35172c62febfd67a1856f20faebb00", evmBody, "BSC 的自选代币不在以太坊地址上查询");
    }

    #endregion

    #region Hyperliquid 账户（与币安 / OKX 同一入口）

    [TestMethod]
    public async Task GetSnapshot_ConfiguredHyperliquidCredential_ContributesItsBalance()
    {
        using var world = new PortfolioWorld();
        world.StubHyperliquidAccount(free: 11_000m, locked: 1_345.678m);
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        var source = snapshot.Sources.Single(row => row.Name == "Hyperliquid 实盘永续");
        Assert.AreEqual(PortfolioSourceState.Ok, source.State);
        Assert.Contains("1 个币种", source.Message!);

        var usdt = snapshot.Holdings.Single(holding => holding.AssetKey == "USDT");
        Assert.AreEqual((12_345.678m, 1m), (usdt.Quantity, usdt.Price), "可用 + 冻结，USDT 按 1 美元计");
        Assert.AreEqual(12_345.678m, snapshot.TotalUsd);
    }

    [TestMethod]
    public async Task GetSnapshot_WithoutHyperliquidCredential_AddsNoHyperliquidSource()
    {
        using var world = new PortfolioWorld();
        world.StubFx(7m);

        var snapshot = await world.Service.GetSnapshotAsync();

        Assert.IsFalse(
            snapshot.Sources.Any(row => row.Name.StartsWith("Hyperliquid")),
            "没配凭证时不出这条来源");
        Assert.AreEqual(0, world.RequestsTo(PortfolioWorld.HyperliquidHost), "没配凭证时不得请求 Hyperliquid");
    }

    [TestMethod]
    public async Task GetSnapshot_HyperliquidFailure_IsIsolatedFromOtherSources()
    {
        using var world = new PortfolioWorld();
        world.StubHyperliquidAccount(free: 1_000m);
        world.StubFx(7m);
        await world.Service.AddWatchAddressAsync("ethereum", PortfolioWorld.EvmHolder, null);
        world.Hosts[PortfolioWorld.EthereumRpcHost] = request => WalletRpcStubs.EvmWallet(request, native: 2m);
        world.StubBinanceTickers(("ETHUSDT", 3_500m));

        var hyperliquid = world.Hyperliquid;
        hyperliquid.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("Hyperliquid 接口暂时不可用"));

        var snapshot = await world.Service.GetSnapshotAsync();

        var failed = snapshot.Sources.Single(row => row.Name.StartsWith("Hyperliquid"));
        Assert.AreEqual(PortfolioSourceState.Failed, failed.State);
        Assert.Contains("Hyperliquid 接口暂时不可用", failed.Message!);
        Assert.AreEqual(7_000m, snapshot.TotalUsd, "Hyperliquid 失败不影响监控地址");
    }

    #endregion

    #region 汇率与基准币种

    [TestMethod]
    public async Task GetSnapshot_FxUnavailable_OnlyTheCnyTotalIsMissing()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.Hosts[PortfolioWorld.FxHost] = _ => PortfolioWorld.BadGateway();
        world.StubExchangeAccount(("BTC", 1m, 0m, 70_000m));

        var cnyBase = await world.Service.GetSnapshotAsync();
        world.Setting.Portfolio.BaseCurrency = PortfolioCurrency.Usd;
        var usdBase = await world.Service.GetSnapshotAsync();

        Assert.IsNull(cnyBase.UsdToCnyRate);
        Assert.IsNotNull(cnyBase.FxError);
        Assert.IsNull(cnyBase.TotalInBase, "资产按美元计价，折成人民币需要汇率；没有汇率时不用假定汇率顶替");
        Assert.AreEqual(70_000m, cnyBase.TotalUsd, "美元合计仍可显示");
        Assert.AreEqual(70_000m, usdBase.TotalInBase, "美元基准不需要汇率");
    }

    [TestMethod]
    public async Task GetSnapshot_BaseCurrencyAndRateFollowSettingsAndFx()
    {
        using var world = new PortfolioWorld(TradingMode.LiveSpot);
        world.StubFx(7.2m);
        world.StubExchangeAccount(("BTC", 1m, 0m, 70_000m));

        var cnyBase = await world.Service.GetSnapshotAsync();
        world.Setting.Portfolio.BaseCurrency = PortfolioCurrency.Usd;
        var usdBase = await world.Service.GetSnapshotAsync();

        Assert.AreEqual((PortfolioCurrency.Cny, 7.2m), (cnyBase.BaseCurrency, cnyBase.UsdToCnyRate));
        Assert.AreEqual(504_000m, cnyBase.TotalInBase, "70000 美元 × 7.2");
        Assert.AreEqual((PortfolioCurrency.Usd, 7.2m), (usdBase.BaseCurrency, usdBase.UsdToCnyRate));
        Assert.AreEqual(70_000m, usdBase.TotalInBase);
    }

    #endregion
}
