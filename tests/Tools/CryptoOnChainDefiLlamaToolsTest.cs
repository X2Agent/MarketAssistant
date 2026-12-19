using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.DataProviders.Web3;

namespace TestMarketAssistant.Tools;

/// <summary>
/// DefiLlama 链上工具的纯映射逻辑：协议解析（多版本归并、CEX 排除）、估值倍数与缺数据降级、稳定币锚定偏离。
/// 网络层由 DefiLlamaClientTest 覆盖，这里只用内存数据。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class CryptoOnChainDefiLlamaToolsTest
{
    private static DefiLlamaProtocol Protocol(
        string name, string slug, string? symbol, decimal? tvl, decimal? change1d = null,
        decimal? mcap = null, string? parent = null, string category = "Dexs", string? geckoId = null) =>
        new()
        {
            Name = name,
            Slug = slug,
            Symbol = symbol,
            Tvl = tvl,
            Change1d = change1d,
            Change7d = change1d,
            Mcap = mcap,
            ParentProtocol = parent,
            Category = category,
            GeckoId = geckoId,
            Chains = ["Ethereum"]
        };

    private static List<DefiLlamaProtocol> ProtocolDirectory() =>
    [
        Protocol("Uniswap V3", "uniswap-v3", "UNI", 1200m, change1d: 1m, parent: "parent#uniswap"),
        Protocol("Uniswap V4", "uniswap-v4", "UNI", 800m, change1d: 6m, parent: "parent#uniswap"),
        Protocol("Uniswap V2", "uniswap-v2", "UNI", 100m, change1d: -100m, parent: "parent#uniswap"),
        Protocol("Aave V3", "aave-v3", "AAVE", 15000m, category: "Lending", parent: "parent#aave"),
        Protocol("Aave V2", "aave-v2", "AAVE", 80m, category: "Lending", parent: "parent#aave"),
        Protocol("Lido", "lido", "LDO", 16000m, mcap: 190m, category: "Liquid Staking", geckoId: "lido-dao"),
        Protocol("Binance CEX", "binance-cex", "BNB", 90000m, category: "CEX", parent: "parent#binance-cex"),
        Protocol("Binance Smart Chain", "binance-smart-chain", "BNB", null, category: "Chain"),
        Protocol("Venus Core Pool", "venus-core-pool", "XVS", 1500m, category: "Lending", parent: "parent#venus-finance"),
        Protocol("Some Fork", "some-fork", "UNI", 3m)
    ];

    #region ResolveProtocolFamily

    [TestMethod]
    public void Resolve_ExactVersionSlug_ReturnsOnlyThatVersion()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "uniswap-v3")!;

        Assert.AreEqual("uniswap-v3", family.SummarySlug);
        Assert.HasCount(1, family.Members);
    }

    [TestMethod]
    [DataRow("Uniswap", DisplayName = "父协议名")]
    [DataRow("uniswap", DisplayName = "父协议 slug")]
    [DataRow("UNI", DisplayName = "代币符号，多个同符号条目取 TVL 合计最大的一族")]
    public void Resolve_ParentNameOrSymbol_MergesAllVersionsUnderParentSlug(string query)
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), query)!;

        Assert.AreEqual("uniswap", family.SummarySlug);
        Assert.HasCount(3, family.Members);
    }

    [TestMethod]
    public void Resolve_GeckoId_MatchesSingleProtocol()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "lido-dao")!;

        Assert.AreEqual("lido", family.SummarySlug);
    }

    [TestMethod]
    public void Resolve_SymbolSharedWithCexReserveAndChainEntry_IgnoresBoth()
    {
        // Binance CEX 的 TVL（储备）远大于任何 DeFi 协议，公链条目没有 TVL：参与模糊匹配都会让 "BNB" 解析成非协议
        Assert.IsNull(CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "BNB"));
    }

    [TestMethod]
    public void Resolve_ExactSlugOfChainEntry_StillResolvesBecauseTheCallerAskedForItExplicitly()
    {
        Assert.AreEqual("binance-smart-chain", CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "binance-smart-chain")!.SummarySlug);
    }

    [TestMethod]
    public void Resolve_Unknown_ReturnsNull()
    {
        Assert.IsNull(CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "no-such-protocol"));
    }

    #endregion

    #region BuildProtocolFundamentals

    [TestMethod]
    public void Build_MultiVersionFamily_SumsTvlAndAggregatesChangeSkippingZeroedVersions()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "Uniswap")!;
        var fees = new DefiLlamaSummary { Name = "Uniswap", Total24h = 1000m, Total30d = 30000m };

        var result = CryptoOnChainTools.BuildProtocolFundamentals(family, fees, revenue: null, dexVolume: null);

        Assert.AreEqual("Uniswap", result.Name);
        Assert.AreEqual("uniswap", result.Slug);
        Assert.AreEqual(2100m, result.TvlUsd);
        // V3 +1% 与 V4 +6% 合计：(1200+800) / (1200/1.01 + 800/1.06) - 1；TVL 归零的 V2（-100%）不参与，避免除零
        var expected = (2000m / (1200m / 1.01m + 800m / 1.06m) - 1) * 100;
        Assert.AreEqual(decimal.Round(expected, 2), result.TvlChange1dPercent);
        StringAssert.Contains(result.Notes.First(), "3 个版本合计");
    }

    [TestMethod]
    public void Build_WithMarketCap_ComputesRatiosFromAnnualizedThirtyDayTotals()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "lido")!;
        var fees = new DefiLlamaSummary { Total24h = 1m, Total30d = 30m };
        var revenue = new DefiLlamaSummary { Total24h = 1m, Total30d = 15m };

        var result = CryptoOnChainTools.BuildProtocolFundamentals(family, fees, revenue, dexVolume: null);

        Assert.AreEqual(190m, result.MarketCapUsd);
        Assert.AreEqual(decimal.Round(190m / 16000m, 2), result.MarketCapToTvl);
        // 年化手续费 = 30 × 365 / 30 = 365
        Assert.AreEqual(decimal.Round(190m / 365m, 2), result.MarketCapToAnnualizedFees);
        Assert.AreEqual(decimal.Round(190m / 182.5m, 2), result.MarketCapToAnnualizedRevenue);
        Assert.IsNull(result.DexVolume24hUsd, "非 DEX 协议没有成交量，保持 null");
    }

    [TestMethod]
    public void Build_WithoutMarketCapOrFees_DegradesToNullRatiosWithNotes()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "aave-v3")!;

        var result = CryptoOnChainTools.BuildProtocolFundamentals(family, fees: null, revenue: null, dexVolume: null);

        Assert.IsNull(result.MarketCapUsd);
        Assert.IsNull(result.MarketCapToTvl);
        Assert.IsNull(result.MarketCapToAnnualizedFees);
        Assert.IsNull(result.Fees24hUsd);
        Assert.AreEqual(15000m, result.TvlUsd);
        Assert.IsTrue(result.Notes.Any(note => note.Contains("没有该协议的手续费数据")));
        Assert.IsTrue(result.Notes.Any(note => note.Contains("未提供该协议代币的市值")));
    }

    [TestMethod]
    public void Build_ZeroFees_DoesNotDivideByZero()
    {
        var family = CryptoOnChainTools.ResolveProtocolFamily(ProtocolDirectory(), "lido")!;

        var result = CryptoOnChainTools.BuildProtocolFundamentals(
            family, new DefiLlamaSummary { Total30d = 0m }, revenue: null, dexVolume: null);

        Assert.IsNull(result.MarketCapToAnnualizedFees);
    }

    #endregion

    #region BuildChainEconomy

    [TestMethod]
    public void BuildChainEconomy_MissingDimensions_AreNullWithNotes()
    {
        var chain = new DefiLlamaChain { Name = "Base", TokenSymbol = null, Tvl = 4607310219.5m };

        var result = CryptoOnChainTools.BuildChainEconomy(chain, dexVolume: null, fees: new DefiLlamaSummary { Total24h = 6972028.619999m, Change1d = -33.88m });

        Assert.AreEqual(4607310219.5m, result.TvlUsd);
        Assert.IsNull(result.DexVolume24hUsd);
        Assert.AreEqual(6972028.62m, result.Fees24hUsd);
        Assert.AreEqual(-33.88m, result.FeesChange1dPercent);
        Assert.IsTrue(result.Notes.Single().Contains("DEX 成交量"));
    }

    #endregion

    #region SelectStablecoins

    private static DefiLlamaStablecoin Coin(
        string symbol, decimal? price, decimal? circulating, decimal? previousDay = null,
        decimal? previousWeek = null, decimal? previousMonth = null, string pegType = "peggedUSD") =>
        new()
        {
            Symbol = symbol,
            Name = symbol + " Coin",
            PegType = pegType,
            PegMechanism = "fiat-backed",
            Price = price,
            Circulating = new DefiLlamaPeggedAmount { PeggedUsd = circulating },
            CirculatingPrevDay = new DefiLlamaPeggedAmount { PeggedUsd = previousDay },
            CirculatingPrevWeek = new DefiLlamaPeggedAmount { PeggedUsd = previousWeek },
            CirculatingPrevMonth = new DefiLlamaPeggedAmount { PeggedUsd = previousMonth }
        };

    [TestMethod]
    public void SelectStablecoins_WithoutSymbol_ReturnsLargestUsdPeggedOnly()
    {
        var coins = new List<DefiLlamaStablecoin>
        {
            Coin("USDT", 0.99910504m, 1000m),
            Coin("EURC", 1.08m, 5000m, pegType: "peggedEUR"),
            Coin("USDC", 0.9998893058m, 400m),
            Coin("GHOST", 1m, circulating: null)
        };

        var result = CryptoOnChainTools.SelectStablecoins(coins, symbol: null);

        Assert.AreSequenceEqual(["USDT", "USDC"], result.Select(coin => coin.Symbol).ToList());
    }

    [TestMethod]
    public void SelectStablecoins_ComputesPegDeviationInBpsAndSupplyChanges()
    {
        var coins = new List<DefiLlamaStablecoin>
        {
            Coin("USDf", 0.9959105862971918m, 1100m, previousDay: 1000m, previousWeek: 1100m, previousMonth: 550m)
        };

        var status = CryptoOnChainTools.SelectStablecoins(coins, "usdf").Single();

        // (0.99591 - 1) × 10000 ≈ -40.89 bps，低于 1 美元为负
        Assert.AreEqual(-40.89m, status.PegDeviationBps);
        Assert.AreEqual(10m, status.Change1dPercent);
        Assert.AreEqual(0m, status.Change7dPercent);
        Assert.AreEqual(100m, status.Change30dPercent);
    }

    [TestMethod]
    public void SelectStablecoins_WithoutPrice_DeviationIsUnknownNotZero()
    {
        var status = CryptoOnChainTools.SelectStablecoins([Coin("UNPRICED", price: null, circulating: 100m, previousDay: 0m)], "UNPRICED").Single();

        Assert.IsNull(status.PriceUsd);
        Assert.IsNull(status.PegDeviationBps);
        Assert.IsNull(status.Change1dPercent, "前值为 0 无法计算变化率，保持 null");
    }

    [TestMethod]
    public void SelectStablecoins_UnknownSymbol_ReturnsEmpty()
    {
        Assert.IsEmpty(CryptoOnChainTools.SelectStablecoins([Coin("USDT", 1m, 1000m)], "NOPE"));
    }

    #endregion
}
