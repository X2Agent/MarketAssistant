using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Archive;
using static TestMarketAssistant.Application.TrackRecordHarness;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class ReportArchiveOpinionTrackingTest
{
    private TrackRecordHarness _harness = null!;

    [TestInitialize]
    public void Setup() => _harness = new TrackRecordHarness();

    [TestCleanup]
    public void Cleanup() => _harness.Dispose();

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TrackOpinionAsync_ExistingReport_IsIdempotentAndPauseCanResume()
    {
        await _harness.SeedAsync("BTCUSDT", Day0);
        var reportId = (await _harness.Archive.GetSummariesAsync("BTCUSDT")).Single().Id;

        Assert.IsTrue(await _harness.Archive.TrackOpinionAsync(reportId));
        Assert.IsTrue(await _harness.Archive.SetOpinionPausedAsync(reportId, true));
        Assert.IsTrue(await _harness.Archive.TrackOpinionAsync(reportId));
        Assert.AreEqual(true, await _harness.Archive.GetOpinionPausedAsync(reportId));
        Assert.AreEqual(0, (await _harness.Archive.GetActiveOpinionsAsync(MarketType.Crypto)).Count);
        Assert.IsTrue(await _harness.Archive.SetOpinionPausedAsync(reportId, false));
        Assert.AreEqual(false, await _harness.Archive.GetOpinionPausedAsync(reportId));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RemoveOpinionTrackingAsync_RemovesOnlyIntentAndRejectsUnknownReport()
    {
        await _harness.SeedAsync("BTCUSDT", Day0);
        var reportId = (await _harness.Archive.GetSummariesAsync("BTCUSDT")).Single().Id;
        await _harness.Archive.TrackOpinionAsync(reportId);

        Assert.IsFalse(await _harness.Archive.RemoveOpinionTrackingAsync(reportId + 500));
        Assert.IsTrue(await _harness.Archive.RemoveOpinionTrackingAsync(reportId));
        Assert.IsNull(await _harness.Archive.GetOpinionPausedAsync(reportId));
        Assert.IsNotNull(await _harness.Archive.LoadAsync(reportId));
        Assert.HasCount(1, await _harness.Archive.GetSignalsForReportAsync(reportId));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetTrackedOpinionsAsync_FiltersMarketAssetAndLocalDateWithoutRemovingPausedHistory()
    {
        await _harness.SeedAsync("BTCUSDT", Day0);
        var share = new MarketAssistant.Agents.MarketAnalysis.Models.MarketAnalysisReport
        {
            AssetSymbol = "BTC",
            MarketType = MarketType.AShare,
            CreatedAt = Day0.AddDays(1),
            CoordinatorResult = new() { TimeHorizon = MarketAssistant.Agents.MarketAnalysis.Models.Duration.ShortTerm }
        };
        await _harness.Archive.SaveAsync(share);
        var reports = await _harness.Archive.GetSummariesAsync("BTCUSDT", marketType: MarketType.Crypto);
        var cryptoId = reports.Single().Id;
        var all = await _harness.Archive.GetSummariesAsync("BTC");
        var shareId = all.Single().Id;
        await _harness.Archive.TrackOpinionAsync(cryptoId);
        await _harness.Archive.TrackOpinionAsync(shareId);
        await _harness.Archive.SetOpinionPausedAsync(cryptoId, true);

        var crypto = await _harness.Archive.GetTrackedOpinionsAsync(MarketType.Crypto, "btc", Day0.ToLocalTime().Date, Day0.ToLocalTime().Date);
        var active = await _harness.Archive.GetActiveOpinionsAsync(MarketType.Crypto);
        var shares = await _harness.Archive.GetTrackedOpinionsAsync(MarketType.AShare);

        Assert.HasCount(1, crypto);
        Assert.IsTrue(crypto[0].IsPaused);
        Assert.IsEmpty(active);
        Assert.AreEqual(MarketType.AShare, shares.Single().Report.MarketType);
    }
}
