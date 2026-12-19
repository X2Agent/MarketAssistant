using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.DataProviders.Derivatives;

namespace TestMarketAssistant.Application;

/// <summary>
/// 候选池构建（纯计算）：必须两个场所都有合约才入选、按较小一侧持仓量排序、千倍合约名归一后能对上。
/// 这些规则错了会静默产出"做不成的机会"或"永远对不上的币"，所以逐条锁住。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ArbitrageUniverseBuilderTest
{
    private static Dictionary<string, IReadOnlyDictionary<string, decimal>> Venues(
        params (string Venue, Dictionary<string, decimal> OpenInterest)[] venues) =>
        venues.ToDictionary(venue => venue.Venue, venue => (IReadOnlyDictionary<string, decimal>)venue.OpenInterest);

    [TestMethod]
    public void ToBaseSymbol_StripsVenueNamingAndUnitPrefixes()
    {
        // OKX 的 instId、Binance 的千倍合约、Hyperliquid 的 k 前缀都要折成同一个基础币种
        Assert.AreEqual("BTC", DerivativeContractNames.ToBaseSymbol("BTC-USDT-SWAP"));
        Assert.AreEqual("PEPE", DerivativeContractNames.ToBaseSymbol("1000PEPEUSDT"));
        Assert.AreEqual("PEPE", DerivativeContractNames.ToBaseSymbol("kPEPE"));
        Assert.AreEqual("PEPE", DerivativeContractNames.ToBaseSymbol("PEPE-USDT-SWAP"));
        Assert.AreEqual("MOG", DerivativeContractNames.ToBaseSymbol("1000000MOGUSDT"));
        Assert.AreEqual("BTC", DerivativeContractNames.ToBaseSymbol("BTCUSDT"));
        Assert.IsNull(DerivativeContractNames.ToBaseSymbol(null));
        Assert.IsNull(DerivativeContractNames.ToBaseSymbol("   "));
    }

    [TestMethod]
    public void ToBaseSymbol_DoesNotStripUppercaseKCoins()
    {
        // KAS / KAVA 本身以大写 K 开头，只有 Hyperliquid 的小写 k 才是千倍前缀
        Assert.AreEqual("KAS", DerivativeContractNames.ToBaseSymbol("KAS"));
        Assert.AreEqual("KAVA", DerivativeContractNames.ToBaseSymbol("KAVA-USDT-SWAP"));
        Assert.AreEqual("PEPE", DerivativeContractNames.ToBaseSymbol("kPEPE"));
    }

    [TestMethod]
    public void ToBaseSymbol_KeepsDigitLedSymbols()
    {
        // 0G、1INCH、2Z 这类以数字开头的币种不能被当作前缀剥掉
        Assert.AreEqual("0G", DerivativeContractNames.ToBaseSymbol("0G-USDT-SWAP"));
        Assert.AreEqual("1INCH", DerivativeContractNames.ToBaseSymbol("1INCH-USDT-SWAP"));
    }

    [TestMethod]
    public void Build_RequiresAtLeastTwoVenues()
    {
        var venues = Venues(
            ("OKX", new() { ["BTC"] = 1_000_000m, ["ETH"] = 500_000m }),
            ("Hyperliquid", new() { ["BTC"] = 2_000_000m }));

        var candidates = ArbitrageUniverseBuilder.Build(venues, 10);

        Assert.HasCount(1, candidates, "只在 OKX 上市的 ETH 构不成两条腿");
        Assert.AreEqual("BTC", candidates[0].Symbol);
    }

    [TestMethod]
    public void Build_SortsByTheSmallerSideNotTheSum()
    {
        // A：一边很厚一边很薄（较小值 1k）；B：两边都中等（较小值 10k）。按合计 A 更大，但按较小值 B 更能做
        var venues = Venues(
            ("OKX", new() { ["A"] = 50_000_000m, ["B"] = 10_000m }),
            ("Hyperliquid", new() { ["A"] = 1_000m, ["B"] = 12_000m }));

        var candidates = ArbitrageUniverseBuilder.Build(venues, 10);

        Assert.AreSequenceEqual(["B", "A"], candidates.Select(candidate => candidate.Symbol).ToList());
        Assert.AreEqual(10_000m, candidates[0].SmallerOpenInterestUsd);
        Assert.AreEqual(1_000m, candidates[1].SmallerOpenInterestUsd);
    }

    [TestMethod]
    public void Build_WithMoreThanTwoVenues_RanksByTheBestPairNotTheThinnestVenue()
    {
        // A：{50M, 40M, 1K}，最优腿对 50M×40M，较小一侧 40M；B：{30M, 20M, 20M} → 20M；C：{900M, 1K, 1K} 只有 1K。
        // 对全部场所取最小值时 A 会被第三个很薄的场所拖到 1K，排在 B 之后——它不必是 A 的对冲腿
        var venues = Venues(
            ("OKX", new() { ["A"] = 50_000_000m, ["B"] = 30_000_000m, ["C"] = 900_000_000m }),
            ("Hyperliquid", new() { ["A"] = 40_000_000m, ["B"] = 20_000_000m, ["C"] = 1_000m }),
            ("Bitget", new() { ["A"] = 1_000m, ["B"] = 20_000_000m, ["C"] = 1_000m }));

        var candidates = ArbitrageUniverseBuilder.Build(venues, 10);

        Assert.AreSequenceEqual(["A", "B", "C"], candidates.Select(candidate => candidate.Symbol).ToList());
        Assert.AreEqual(40_000_000m, candidates[0].SmallerOpenInterestUsd);
        Assert.AreEqual(20_000_000m, candidates[1].SmallerOpenInterestUsd);
        Assert.AreEqual(1_000m, candidates[2].SmallerOpenInterestUsd);
    }

    [TestMethod]
    public void Build_WithMoreThanTwoVenues_ExcludesCoinsWhereOnlyOneVenueHasDepth()
    {
        var venues = Venues(
            ("OKX", new() { ["D"] = 5_000_000m }),
            ("Hyperliquid", new() { ["D"] = 0m }),
            ("Bitget", new() { ["D"] = 0m }));

        Assert.IsEmpty(ArbitrageUniverseBuilder.Build(venues, 10), "只有一个场所有深度，构不成两条腿");
    }

    [TestMethod]
    public void Build_RespectsTheLimit()
    {
        var okx = new Dictionary<string, decimal>();
        var hyperliquid = new Dictionary<string, decimal>();
        for (var index = 0; index < 20; index++)
        {
            okx[$"C{index}"] = 1_000_000m + index;
            hyperliquid[$"C{index}"] = 1_000_000m + index;
        }

        var candidates = ArbitrageUniverseBuilder.Build(Venues(("OKX", okx), ("Hyperliquid", hyperliquid)), 5);

        Assert.HasCount(5, candidates);
    }

    [TestMethod]
    public void Build_NonPositiveLimit_FallsBackToDefault()
    {
        var venues = Venues(
            ("OKX", new() { ["BTC"] = 1_000_000m }),
            ("Hyperliquid", new() { ["BTC"] = 1_000_000m }));

        var candidates = ArbitrageUniverseBuilder.Build(venues, 0);

        Assert.HasCount(1, candidates);
    }

    [TestMethod]
    public void Build_ExcludesZeroOpenInterest()
    {
        var venues = Venues(
            ("OKX", new() { ["BTC"] = 0m }),
            ("Hyperliquid", new() { ["BTC"] = 1_000_000m }));

        Assert.IsEmpty(ArbitrageUniverseBuilder.Build(venues, 10), "持仓量为 0 的合约没有深度可言，不能入选");
    }

    [TestMethod]
    public void Build_EmptyInput_YieldsNothing()
    {
        Assert.IsEmpty(ArbitrageUniverseBuilder.Build(Venues(), 10));
    }
}
