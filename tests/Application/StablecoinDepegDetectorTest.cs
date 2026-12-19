using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.DataProviders.Web3;

namespace TestMarketAssistant.Application;

/// <summary>
/// 稳定币脱锚判定：以 DefiLlama 价格相对 1 美元的偏离为准，交易所报价只作第二来源展示。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class StablecoinDepegDetectorTest
{
    private static DefiLlamaStablecoin Coin(
        string symbol,
        decimal? price,
        decimal? circulatingUsd = 10_000_000_000m,
        string pegType = "peggedUSD") =>
        new()
        {
            Symbol = symbol,
            Name = symbol + " coin",
            PegType = pegType,
            Price = price,
            Circulating = circulatingUsd is null ? null : new DefiLlamaPeggedAmount { PeggedUsd = circulatingUsd }
        };

    private static readonly IReadOnlyDictionary<string, decimal> NoVenuePrices = new Dictionary<string, decimal>();

    [TestMethod]
    public void Evaluate_FlagsOnlyDeviationsReachingThreshold_AndSortsByAbsoluteDeviation()
    {
        var statuses = StablecoinDepegDetector.Evaluate(
            [Coin("USDC", 0.9998m), Coin("USDe", 0.9920m), Coin("DAI", 1.0050m), Coin("FDUSD", 1.0010m)],
            NoVenuePrices,
            thresholdPercent: 0.5m);

        Assert.AreSequenceEqual(["USDe", "DAI", "FDUSD", "USDC"], statuses.Select(status => status.Symbol).ToList(), "按偏离绝对值从大到小");
        Assert.IsTrue(statuses.Single(status => status.Symbol == "USDe").IsDepegged);
        Assert.AreEqual(-0.8m, statuses.Single(status => status.Symbol == "USDe").DeviationPercent);
        Assert.IsTrue(statuses.Single(status => status.Symbol == "DAI").IsDepegged, "刚好达到阈值也算脱锚（+0.5%）");
        Assert.IsFalse(statuses.Single(status => status.Symbol == "FDUSD").IsDepegged);
        Assert.IsFalse(statuses.Single(status => status.Symbol == "USDC").IsDepegged);
    }

    [TestMethod]
    public void Evaluate_IgnoresLongTailNonUsdPegAndUnpricedCoins()
    {
        var statuses = StablecoinDepegDetector.Evaluate(
            [
                Coin("TINY", 0.90m, circulatingUsd: StablecoinDepegDetector.MinCirculatingUsd - 1),
                Coin("EURC", 1.08m, pegType: "peggedEUR"),
                Coin("NOPRICE", null),
                Coin("NOSUPPLY", 0.99m, circulatingUsd: null),
                Coin("USDC", 0.9998m)
            ],
            NoVenuePrices,
            thresholdPercent: 0.5m);

        Assert.AreSequenceEqual(["USDC"], statuses.Select(status => status.Symbol).ToList(), "长尾稳定币、非美元锚定、无价格或无流通量的不参与判定");
    }

    [TestMethod]
    public void Evaluate_AttachesVenuePriceBySymbolIgnoringCaseWithoutAffectingDepegVerdict()
    {
        var venuePrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["usde"] = 0.9985m };

        var statuses = StablecoinDepegDetector.Evaluate([Coin("USDe", 1.0000m), Coin("USDC", 0.9998m)], venuePrices, 0.5m);

        var usde = statuses.Single(status => status.Symbol == "USDe");
        Assert.AreEqual(0.9985m, usde.VenuePrice);
        Assert.IsFalse(usde.IsDepegged, "交易所报价只展示，判定以 DefiLlama 价格为准");
        Assert.IsNull(statuses.Single(status => status.Symbol == "USDC").VenuePrice);
    }

    [TestMethod]
    public void DisplayText_FormatsDeviationAndVenueAvailability()
    {
        var status = StablecoinDepegDetector.Evaluate([Coin("USDe", 0.9920m)], new Dictionary<string, decimal> { ["USDe"] = 0.9915m }, 0.5m).Single();

        Assert.AreEqual("-0.80%", status.DeviationText);
        Assert.AreEqual("$0.9920", status.PriceText);
        Assert.AreEqual("脱锚", status.StatusText);
        Assert.AreEqual("币安 USDe/USDT 0.9915", status.VenueText);
        Assert.AreEqual("流通 $10.00B", status.CirculatingText);
    }
}
