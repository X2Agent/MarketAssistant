using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Arbitrage;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资金费类腿组合的挑选：比较一律用年化值，结算周期不同的场所不能直接比单期费率。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class FundingCandidateFinderTest
{
    private static VenueDerivativesQuote Quote(
        string venue,
        decimal? ratePercent,
        int? intervalHours,
        decimal? annualizedPercent,
        decimal? markPrice = 100m,
        decimal? openInterestUsd = 1_000_000m) =>
        new()
        {
            Venue = venue,
            Status = VenueDataStatus.Available,
            Contract = "BTCUSDT",
            FundingRatePercent = ratePercent,
            FundingIntervalHours = intervalHours,
            AnnualizedFundingPercent = annualizedPercent,
            MarkPrice = markPrice,
            OpenInterestUsd = openInterestUsd
        };

    private static CrossVenueDerivatives Derivatives(params VenueDerivativesQuote[] venues) =>
        new() { Symbol = "BTC", Venues = [.. venues] };

    [TestMethod]
    public void Find_SamePerPeriodRateOnDifferentIntervals_ComparesByAnnualizedValue()
    {
        // 单期费率都是 0.01%，但 Binance 每 8 小时结算、Hyperliquid 每小时结算：年化相差 8 倍
        var derivatives = Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m),
            Quote("Hyperliquid", 0.01m, 1, 87.6m));

        var spread = FundingCandidateFinder.Find(derivatives, spotPrice: null).Single();

        Assert.AreEqual(ArbitrageKind.FundingSpread, spread.Kind);
        Assert.AreEqual("空 Hyperliquid / 多 Binance", spread.Structure);
        Assert.AreEqual(87.6m - 10.95m, spread.GrossAnnualizedPercent, "毛年化必须是年化费率之差，而不是单期费率之差（那样会得到 0）");
        Assert.AreEqual("Hyperliquid", spread.IncomeLeg.Venue);
        Assert.AreEqual("Binance", spread.PayLeg!.Venue);
    }

    [TestMethod]
    public void Find_WithSpotPriceAndPositiveHighestRate_AddsSpotPerpCarryWithBasis()
    {
        var derivatives = Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m, markPrice: 100.5m),
            Quote("OKX", -0.002598m, 8, -2.84m));

        var candidates = FundingCandidateFinder.Find(derivatives, spotPrice: 100m);

        var carry = candidates.Single(candidate => candidate.Kind == ArbitrageKind.SpotPerpCarry);
        Assert.AreEqual("现货 + 空 Binance", carry.Structure);
        Assert.AreEqual(10.95m, carry.GrossAnnualizedPercent);
        Assert.AreEqual(0.5m, carry.BasisPercent, "基差 = (永续标记价 − 现货价) ÷ 现货价");
        Assert.IsNull(carry.PayLeg, "期现结构的多头腿是现货，不是永续");
        Assert.AreEqual(2, candidates.Count);
    }

    [TestMethod]
    [DataRow("100.5", "100", 50.0, "+50")]
    [DataRow("99.7", "100", -30.0, "-30")]
    [DataRow("100", "100", 0.0, "0")]
    public void Find_CrossVenue_EntrySpreadIsTheShortMarkMinusTheLongMarkOverTheLongMark(
        string shortMark, string longMark, double expectedBps, string expectedText)
    {
        // 做空收取资金费的 Hyperliquid、做多支付一侧的 Binance：高价卖低价买为正，反之为不利价差
        var derivatives = Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m, markPrice: decimal.Parse(longMark, System.Globalization.CultureInfo.InvariantCulture)),
            Quote("Hyperliquid", 0.01m, 1, 87.6m, markPrice: decimal.Parse(shortMark, System.Globalization.CultureInfo.InvariantCulture)));

        var spread = FundingCandidateFinder.Find(derivatives, spotPrice: null).Single();

        Assert.AreEqual((decimal)expectedBps, spread.EntrySpreadBps!.Value, 0.0001m);
        Assert.Contains($"入场价差 {expectedText} bps", spread.Summary);
    }

    [TestMethod]
    public void Find_CrossVenue_WhenEitherMarkPriceIsMissing_HasNoEntrySpread()
    {
        var derivatives = Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m, markPrice: null),
            Quote("Hyperliquid", 0.01m, 1, 87.6m, markPrice: 100m));

        var spread = FundingCandidateFinder.Find(derivatives, spotPrice: null).Single();

        Assert.IsNull(spread.EntrySpreadBps, "缺一侧标记价就不判断价差，不用 0 冒充");
        Assert.DoesNotContain("入场价差", spread.Summary);
    }

    [TestMethod]
    public void Find_SpotPerp_HasABasisButNoEntrySpread()
    {
        var derivatives = Derivatives(Quote("Binance", 0.01m, 8, 10.95m, markPrice: 100.5m));

        var carry = FundingCandidateFinder.Find(derivatives, spotPrice: 100m).Single();

        Assert.IsNull(carry.EntrySpreadBps, "期现的价差用基差表达，不是跨所入场价差");
        Assert.AreEqual(0.5m, carry.BasisPercent);
    }

    [TestMethod]
    public void Find_HighestRateNotPositive_HasNoSpotPerpCarry()
    {
        var derivatives = Derivatives(
            Quote("Binance", -0.01m, 8, -10.95m),
            Quote("OKX", -0.002598m, 8, -2.84m));

        var candidates = FundingCandidateFinder.Find(derivatives, spotPrice: 100m);

        Assert.IsTrue(candidates.All(candidate => candidate.Kind == ArbitrageKind.FundingSpread), "最高费率为负时空头要付费，不构成期现套保的收入");
    }

    [TestMethod]
    public void Find_VenueWithoutAnnualizedRate_IsExcludedFromComparison()
    {
        // 结算周期未知的场所没有年化值，不能参与比较
        var derivatives = Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m),
            Quote("OKX", 0.05m, null, null));

        var candidates = FundingCandidateFinder.Find(derivatives, spotPrice: null);

        Assert.AreEqual(0, candidates.Count, "只剩一个可比较的场所且没有现货价：没有任何组合");
    }

    [TestMethod]
    public void Find_EqualRatesOrNoQuotes_ReturnsNothing()
    {
        Assert.AreEqual(0, FundingCandidateFinder.Find(Derivatives(), spotPrice: 100m).Count);

        var equal = Derivatives(Quote("Binance", 0.01m, 8, 10.95m), Quote("OKX", 0.01m, 8, 10.95m));
        Assert.IsTrue(FundingCandidateFinder.Find(equal, spotPrice: null).Count == 0, "费率相同没有价差可言");
    }

    [TestMethod]
    public void SmallerOpenInterest_TakesTheThinnerLegAndUnknownStaysUnknown()
    {
        var bothKnown = FundingCandidateFinder.Find(Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m, openInterestUsd: 5_000_000m),
            Quote("Hyperliquid", 0.01m, 1, 87.6m, openInterestUsd: 300_000m)), spotPrice: null).Single();
        var oneUnknown = FundingCandidateFinder.Find(Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m, openInterestUsd: null),
            Quote("Hyperliquid", 0.01m, 1, 87.6m, openInterestUsd: 300_000m)), spotPrice: null).Single();

        Assert.AreEqual(300_000m, bothKnown.SmallerOpenInterestUsd);
        Assert.IsNull(oneUnknown.SmallerOpenInterestUsd, "任一腿持仓量未知时容量未知，不能用另一腿冒充");
    }

    [TestMethod]
    public void Sources_ListSpotAndPerpVenueForCarryAndBothVenuesForSpread()
    {
        var candidates = FundingCandidateFinder.Find(Derivatives(
            Quote("Binance", 0.01m, 8, 10.95m),
            Quote("Hyperliquid", 0.01m, 1, 87.6m)), spotPrice: 100m);

        var spread = candidates.Single(candidate => candidate.Kind == ArbitrageKind.FundingSpread);
        var carry = candidates.Single(candidate => candidate.Kind == ArbitrageKind.SpotPerpCarry);
        Assert.AreSequenceEqual(["Hyperliquid", "Binance"], spread.Sources.ToList());
        Assert.AreSequenceEqual(["币安现货", "Hyperliquid"], carry.Sources.ToList());
    }
}
