using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;
using static TestMarketAssistant.Application.TrackRecordHarness;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class TrackRecordOpinionReviewTest
{
    private TrackRecordHarness _harness = null!;

    [TestInitialize]
    public void Setup() => _harness = new TrackRecordHarness();

    [TestCleanup]
    public void Cleanup() => _harness.Dispose();

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ReviewOpinionAsync_CexCryptoSignal_UsesBacktestEngineAndReportsEachSignal()
    {
        _harness.KLines.Series["BTCUSDT"] = RisingSeries(70);
        await _harness.SeedAsync("BTCUSDT", Day0.AddHours(10), analystSignals: TwoAnalysts());
        var id = (await _harness.Archive.GetSummariesAsync("BTCUSDT")).Single().Id;

        var reviews = await _harness.Service.ReviewOpinionAsync(id);

        Assert.HasCount(3, reviews);
        Assert.AreEqual(SignalReviewStatus.Settled, reviews.Single(review => review.Signal.IsCoordinator).Status);
        Assert.AreEqual(100m + 1m, reviews.Single(review => review.Signal.IsCoordinator).Outcome!.EntryPrice);
        Assert.IsTrue(reviews.Single(review => review.Signal.IsCoordinator).Outcome!.NetReturn > 0);
        Assert.IsTrue(reviews.Single(review => review.Signal.IsCoordinator).Outcome!.BenchmarkReturn > 0);
        Assert.IsTrue(reviews.Any(review => review.Signal.Source == "TechnicalAnalyst" && review.Direction == SignalDirection.Long));
        Assert.IsTrue(reviews.Any(review => review.Signal.Source == "MarketSentimentAnalyst" && review.Direction == SignalDirection.Short));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ReviewOpinionAsync_DexSignal_ShowsPoolDataStatusWithoutCexReturn()
    {
        const string token = "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933";
        _harness.KLines.Series[token] = RisingSeries(70);
        await _harness.SeedAsync(token, Day0.AddHours(10));
        var id = (await _harness.Archive.GetSummariesAsync(token)).Single().Id;

        var review = (await _harness.Service.ReviewOpinionAsync(id)).Single();

        Assert.AreEqual(SignalReviewStatus.IncomparableDex, review.Status);
        Assert.IsNull(review.Outcome);
        Assert.Contains("DEX", review.Explanation);
        Assert.Contains("不生成可比收益", review.Explanation);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ReviewOpinionAsync_AShareSignal_DoesNotRequestCryptoCandles()
    {
        await _harness.Archive.SaveAsync(new MarketAnalysisReport
        {
            AssetSymbol = "600000",
            MarketType = MarketType.AShare,
            CreatedAt = Day0.AddHours(10),
            CoordinatorResult = new() { InvestmentRating = InvestmentRating.Buy, TimeHorizon = Duration.ShortTerm }
        });
        var id = (await _harness.Archive.GetSummariesAsync("600000", marketType: MarketType.AShare)).Single().Id;

        var review = (await _harness.Service.ReviewOpinionAsync(id)).Single();

        Assert.AreEqual(SignalReviewStatus.UnsupportedMarket, review.Status);
        Assert.IsEmpty(_harness.KLines.Requests);
        Assert.IsNull(review.Outcome);
        Assert.Contains("A 股", review.Explanation);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ReviewOpinionAsync_CexPriceFailure_IsNotReportedAsMissingPrice()
    {
        _harness.KLines.Failing.Add("BTCUSDT");
        await _harness.SeedAsync("BTCUSDT", Day0.AddHours(10));
        var id = (await _harness.Archive.GetSummariesAsync("BTCUSDT")).Single().Id;

        var review = (await _harness.Service.ReviewOpinionAsync(id)).Single();

        Assert.AreEqual(SignalReviewStatus.PriceFailed, review.Status);
        Assert.Contains("重试", review.Explanation);
        Assert.IsNull(review.Outcome);
    }
}
