using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.DataProviders.Web3;

namespace TestMarketAssistant.Application;

/// <summary>
/// DEX 主池挑选：按符号搜索会混入大量同名山寨币，必须同时满足符号、流动性、成交量与价格接近 CEX 才算可比较的主池。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class DexMainPoolSelectorTest
{
    private static DexScreenerPair Pair(
        string symbol = "PEPE",
        string? priceUsd = "0.00001020",
        decimal? liquidityUsd = 30_000_000m,
        decimal? volume24hUsd = 10_000_000m,
        string chain = "ethereum") =>
        new()
        {
            ChainId = chain,
            DexId = "uniswap",
            BaseToken = new DexScreenerToken { Symbol = symbol, Address = "0xabc" },
            PriceUsd = priceUsd,
            Liquidity = liquidityUsd is null ? null : new DexScreenerLiquidity { Usd = liquidityUsd },
            Volume = volume24hUsd is null ? null : new DexScreenerVolume { H24 = volume24hUsd }
        };

    private const decimal CexPrice = 0.00001m;

    [TestMethod]
    public void Select_PicksTheMostLiquidQualifyingPool()
    {
        var shallow = Pair(liquidityUsd: 2_000_000m, chain: "base");
        var deep = Pair(liquidityUsd: 30_000_000m, chain: "ethereum");

        var pool = DexMainPoolSelector.Select("PEPE", CexPrice, [shallow, deep]);

        Assert.IsNotNull(pool);
        Assert.AreSame(deep, pool.Pair);
        Assert.AreEqual(0.0000102m, pool.PriceUsd);
        Assert.AreEqual(30_000_000m, pool.LiquidityUsd);
    }

    [TestMethod]
    public void Select_SameNameImpostorFarFromCexPrice_IsRejected()
    {
        // 同名山寨币：符号一致、流动性很大，但价格是 CEX 的 5 倍，不是同一资产
        var impostor = Pair(priceUsd: "0.00005000", liquidityUsd: 90_000_000m);

        Assert.IsNull(DexMainPoolSelector.Select("PEPE", CexPrice, [impostor]), "挑不出来就是没有可比较的主池，不能用最接近的凑数");
    }

    [TestMethod]
    public void Select_BelowLiquidityOrVolumeThresholds_IsRejected()
    {
        var thinLiquidity = Pair(liquidityUsd: DexMainPoolSelector.MinLiquidityUsd - 1);
        var thinVolume = Pair(volume24hUsd: DexMainPoolSelector.MinVolume24hUsd - 1);
        var unknownLiquidity = Pair(liquidityUsd: null);
        var unknownVolume = Pair(volume24hUsd: null);

        Assert.IsNull(DexMainPoolSelector.Select("PEPE", CexPrice, [thinLiquidity, thinVolume, unknownLiquidity, unknownVolume]));
    }

    [TestMethod]
    public void Select_SymbolMustMatchIgnoringCase_AndPriceMustParse()
    {
        var otherToken = Pair(symbol: "PEPE2");
        var lowerCase = Pair(symbol: "pepe", liquidityUsd: 1_000_000m);
        var brokenPrice = Pair(priceUsd: "n/a", liquidityUsd: 99_000_000m);
        var zeroPrice = Pair(priceUsd: "0", liquidityUsd: 98_000_000m);

        var pool = DexMainPoolSelector.Select("PEPE", CexPrice, [otherToken, brokenPrice, zeroPrice, lowerCase]);

        Assert.IsNotNull(pool);
        Assert.AreSame(lowerCase, pool.Pair, "符号比较忽略大小写；价格解析失败或为 0 的交易对不参与");
    }

    [TestMethod]
    public void Select_NoPairs_ReturnsNull()
    {
        Assert.IsNull(DexMainPoolSelector.Select("PEPE", CexPrice, []));
    }
}
