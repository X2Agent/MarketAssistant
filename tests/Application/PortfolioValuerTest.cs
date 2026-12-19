using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Infrastructure.Core;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 统一估值：币安币种与链上代币一律按美元计价；低流动性与无池的链上代币不估值；
/// 两类价格源互相隔离，没有需要查价的持仓就不发请求。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PortfolioValuerTest
{
    private static RawPosition Position(
        string assetKey, decimal quantity, PortfolioSourceKind kind = PortfolioSourceKind.Exchange) =>
        new(kind, "来源", MarketType.Crypto, assetKey, quantity);

    private static PortfolioWorld CreateWorld(decimal pepeLiquidityUsd = 5_000_000m)
    {
        var world = new PortfolioWorld();
        world.StubBinanceTickers(("BTCUSDT", 67_000m), ("ETHUSDT", 3_500m));
        world.StubDexPools(("ethereum", PepeAddress, PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", pepeLiquidityUsd)));
        return world;
    }

    [TestMethod]
    public async Task ValueAsync_MixesPriceSources_PricesComeFromTheRightSource()
    {
        using var world = CreateWorld();

        var holdings = await world.Valuer.ValueAsync(
        [
            Position("BTC", 0.5m),
            Position("USDT", 100m),
            Position("ETH", 2m),
            Position(PepeKey, 1_000_000m, kind: PortfolioSourceKind.WatchAddress)
        ]);

        var byKey = holdings.ToDictionary(holding => holding.AssetKey);
        Assert.AreEqual(67_000m, byKey["BTC"].Price);
        Assert.AreEqual(1m, byKey["USDT"].Price, "USDT 按 1 美元计，不查行情");
        Assert.AreEqual(3_500m, byKey["ETH"].Price);
        Assert.AreEqual((0.000003413m, "PEPE"), (byKey[PepeKey].Price, byKey[PepeKey].AssetName));
        Assert.IsTrue(holdings.All(holding => holding.UnvaluedReason is null));
        Assert.AreEqual(1, world.RequestsTo(PortfolioWorld.BinanceHost), "币安全市场行情只请求一次");
    }

    [TestMethod]
    public async Task ValueAsync_ChainTokenLiquidityBelowFloor_IsUnvaluedButFloorItselfIsAccepted()
    {
        using var thin = CreateWorld(pepeLiquidityUsd: PortfolioValuer.MinChainTokenLiquidityUsd - 1m);
        using var exactlyAtFloor = CreateWorld(pepeLiquidityUsd: PortfolioValuer.MinChainTokenLiquidityUsd);

        var thinHolding = (await thin.Valuer.ValueAsync([Position(PepeKey, 1_000_000m)])).Single();
        var floorHolding = (await exactlyAtFloor.Valuer.ValueAsync([Position(PepeKey, 1_000_000m)])).Single();

        Assert.IsNull(thinHolding.Price);
        Assert.IsNull(thinHolding.Value);
        Assert.Contains("低于", thinHolding.UnvaluedReason!);
        Assert.AreEqual(0.000003413m, floorHolding.Price);
    }

    [TestMethod]
    public async Task ValueAsync_ChainTokenWithoutPool_IsUnvaluedWithReason()
    {
        using var world = CreateWorld();

        var holding = (await world.Valuer.ValueAsync(
            [Position("ethereum:0x3333333333333333333333333333333333333333", 5m)])).Single();

        Assert.IsNull(holding.Price);
        Assert.Contains("没有可用的 DEX 交易对", holding.UnvaluedReason!);
    }

    [TestMethod]
    public async Task ValueAsync_CexCoinWithoutUsdtPair_IsUnvalued()
    {
        using var world = CreateWorld();

        var holding = (await world.Valuer.ValueAsync([Position("FOO", 3m)])).Single();

        Assert.IsNull(holding.Price);
        Assert.Contains("没有该币种的 USDT 交易对", holding.UnvaluedReason!);
    }

    [TestMethod]
    public async Task ValueAsync_NothingNeedsAPrice_DoesNotTouchTheNetwork()
    {
        using var world = new PortfolioWorld();

        var holdings = await world.Valuer.ValueAsync([Position("USDT", 100m)]);

        Assert.HasCount(1, holdings);
        Assert.AreEqual(1m, holdings[0].Price);
        Assert.IsEmpty(world.Http.RequestUrls, "只有 USDT（无需查价）时不应发出任何请求");
    }

    [TestMethod]
    public async Task ValueAsync_OnePriceSourceDown_OnlyItsOwnHoldingsAreUnvalued()
    {
        using var world = CreateWorld();
        world.Hosts[PortfolioWorld.BinanceHost] = _ => PortfolioWorld.BadGateway();

        var holdings = await world.Valuer.ValueAsync(
        [
            Position("BTC", 1m),
            Position(PepeKey, 1m, kind: PortfolioSourceKind.WatchAddress)
        ]);

        var byKey = holdings.ToDictionary(holding => holding.AssetKey);
        Assert.IsNull(byKey["BTC"].Price);
        Assert.Contains("币安行情获取失败", byKey["BTC"].UnvaluedReason!);
        Assert.IsNotNull(byKey[PepeKey].Price, "DEX 行情不受币安故障影响");
    }

    [TestMethod]
    public async Task ValueAsync_DexSourceDown_ChainTokensCarryTheFailureReason()
    {
        using var world = CreateWorld();
        world.Hosts[PortfolioWorld.DexScreenerHost] = _ => PortfolioWorld.BadGateway();

        var holdings = await world.Valuer.ValueAsync(
        [
            Position(PepeKey, 1m, kind: PortfolioSourceKind.WatchAddress),
            Position("BTC", 1m)
        ]);

        Assert.IsNull(holdings[0].Price);
        Assert.Contains("链上代币行情获取失败", holdings[0].UnvaluedReason!, "失败要和“没有交易对”区分开");
        Assert.AreEqual(67_000m, holdings[1].Price);
    }
}
