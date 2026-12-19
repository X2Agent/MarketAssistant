using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Application;

/// <summary>
/// 战绩统计口径：Wilson 区间、30 条样本下限、单标的战绩行的文案。
/// 样本下限是验收标准之一：不足 30 条已结算信号时，任何文案里都不能出现百分比。
/// </summary>
[TestClass]
public sealed class SignalStatisticsTest
{
    private static readonly DateTime BaseTime = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private static SignalRecord Signal(
        long reportId = 1,
        string source = AnalystNames.Coordinator,
        InvestmentRating? rating = InvestmentRating.Buy,
        OperationRecommendation? operation = null,
        float? confidence = 80f,
        Duration? horizon = Duration.ShortTerm,
        DateTime? createdAt = null,
        string assetCode = "BTCUSDT") =>
        new(
            ReportId: reportId,
            AssetCode: assetCode,
            MarketType: MarketType.Crypto,
            CreatedAt: createdAt ?? BaseTime,
            Source: source,
            Rating: rating,
            Operation: operation,
            Confidence: confidence,
            Horizon: horizon,
            ReportHorizon: Duration.ShortTerm,
            TargetPriceLow: null,
            TargetPriceHigh: null,
            StopLossPrice: null);

    private static SignalOutcome Outcome(
        bool hit,
        decimal? benchmark = null,
        SignalOutcomeStatus status = SignalOutcomeStatus.Settled,
        bool hadTarget = false,
        SignalExitReason exitReason = SignalExitReason.HoldingPeriodEnd)
    {
        var settled = status == SignalOutcomeStatus.Settled;
        return new SignalOutcome(
            status,
            settled ? exitReason : null,
            null,
            null,
            null,
            null,
            settled ? (hit ? 0.05m : -0.03m) : null,
            settled ? benchmark : null,
            hadTarget);
    }

    private static List<SignalOutcome> Settled(int hits, int misses, decimal? benchmark = null) =>
    [
        .. Enumerable.Range(0, hits).Select(_ => Outcome(true, benchmark)),
        .. Enumerable.Range(0, misses).Select(_ => Outcome(false, benchmark))
    ];

    [TestMethod]
    [TestCategory("Unit")]
    public void WilsonInterval_ShouldMatchKnownReferenceValues()
    {
        var (low, high) = SignalStatistics.WilsonInterval(18, 30);
        Assert.AreEqual(0.4232, low, 0.0005);
        Assert.AreEqual(0.7541, high, 0.0005);

        var (zeroLow, zeroHigh) = SignalStatistics.WilsonInterval(0, 30);
        Assert.AreEqual(0.0, zeroLow, 1e-9);
        Assert.AreEqual(0.1135, zeroHigh, 0.0005);

        var (fullLow, fullHigh) = SignalStatistics.WilsonInterval(30, 30);
        Assert.AreEqual(0.8865, fullLow, 0.0005);
        Assert.AreEqual(1.0, fullHigh, 1e-9);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Summarize_BelowMinimumSamples_ShouldOnlyReportCountsAndNoPercentages()
    {
        var summary = SignalStatistics.Summarize(Settled(hits: 20, misses: 9, benchmark: 0.01m));

        Assert.AreEqual(29, summary.Settled);
        Assert.IsNull(summary.HitRate);
        Assert.IsNull(summary.IntervalLow);
        Assert.IsNull(summary.AverageNetReturn);
        Assert.IsNull(summary.AverageBenchmarkReturn);
        Assert.IsNull(summary.AverageExcessReturn);

        // 验收标准：样本不足时展示文案（现在只剩报告页的单标的战绩行）不得出现百分比
        Assert.DoesNotContain("%", summary.SymbolSentence, $"样本不足时不得展示百分比：{summary.SymbolSentence}");
        Assert.Contains("已结算 29 次", summary.SymbolSentence);
        Assert.Contains("暂不显示命中率", summary.SymbolSentence);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Summarize_AtMinimumSamples_ShouldReportRateIntervalAndExcess()
    {
        var summary = SignalStatistics.Summarize(Settled(hits: 18, misses: 12, benchmark: 0.01m));

        Assert.AreEqual(0.6, summary.HitRate!.Value, 1e-9);
        Assert.AreEqual(0.4232, summary.IntervalLow!.Value, 0.0005);
        Assert.AreEqual(0.7541, summary.IntervalHigh!.Value, 0.0005);
        // 18 × 5% - 12 × 3% = 54% → 平均 1.8%
        Assert.AreEqual(0.018m, summary.AverageNetReturn!.Value, 0.0000001m);
        Assert.AreEqual(0.01m, summary.AverageBenchmarkReturn!.Value, 0.0000001m);
        Assert.AreEqual(0.008m, summary.AverageExcessReturn!.Value, 0.0000001m);
        Assert.AreEqual(
            "该标的近 30 次综合评级信号：命中率 60.0%（95% 区间 42.3%–75.4%），同期 BTC 持有平均 +1.0%，平均超额 +0.8%",
            summary.SymbolSentence);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Summarize_WithoutBenchmark_ShouldStillReportHitRateButNoExcess()
    {
        var summary = SignalStatistics.Summarize(Settled(hits: 18, misses: 12, benchmark: null));

        Assert.IsNotNull(summary.HitRate);
        Assert.IsNull(summary.AverageBenchmarkReturn);
        Assert.IsNull(summary.AverageExcessReturn);
        Assert.DoesNotContain("BTC", summary.SymbolSentence);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Summarize_ShouldCountPendingAndNoPriceDataSeparately()
    {
        List<SignalOutcome> outcomes =
        [
            .. Settled(2, 1),
            Outcome(false, status: SignalOutcomeStatus.Pending),
            Outcome(false, status: SignalOutcomeStatus.Pending),
            Outcome(false, status: SignalOutcomeStatus.NoPriceData)
        ];

        var summary = SignalStatistics.Summarize(outcomes);

        Assert.AreEqual(3, summary.Settled);
        Assert.AreEqual(2, summary.Pending);
        Assert.AreEqual(1, summary.NoPriceData);
        Assert.AreEqual(2, summary.Hits);
        Assert.Contains("已结算 3 次，持有中 2 次，1 次缺行情", summary.SymbolSentence);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Summarize_TargetReachedRate_ShouldNeedThirtySamplesWithTarget()
    {
        // 30 条已结算，其中 29 条带目标价：不足 30，不展示达成率
        List<SignalOutcome> notEnough =
        [
            .. Enumerable.Range(0, 29).Select(_ => Outcome(true, hadTarget: true, exitReason: SignalExitReason.TargetHit)),
            Outcome(true)
        ];
        Assert.IsNull(SignalStatistics.Summarize(notEnough).TargetReachedRate);

        List<SignalOutcome> enough =
        [
            .. Enumerable.Range(0, 12).Select(_ => Outcome(true, hadTarget: true, exitReason: SignalExitReason.TargetHit)),
            .. Enumerable.Range(0, 18).Select(_ => Outcome(false, hadTarget: true))
        ];
        var summary = SignalStatistics.Summarize(enough);
        Assert.AreEqual(0.4, summary.TargetReachedRate!.Value, 1e-9);
        Assert.AreEqual(30, summary.TargetSamples);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void KeepLatestPerDay_ShouldCollapseSameAssetSourceAndUtcDayButNotAcrossThem()
    {
        var day = new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc);
        List<SignalRecord> signals =
        [
            Signal(reportId: 1, createdAt: day.AddHours(1)),
            Signal(reportId: 2, createdAt: day.AddHours(9)),
            Signal(reportId: 3, createdAt: day.AddHours(23)),
            // 不同来源、不同标的、不同 UTC 日都应各自保留
            Signal(reportId: 3, source: AnalystNames.Technical, createdAt: day.AddHours(23)),
            Signal(reportId: 4, createdAt: day.AddHours(5), assetCode: "ETHUSDT"),
            Signal(reportId: 5, createdAt: day.AddDays(1).AddHours(1))
        ];

        var kept = TrackRecordService.KeepLatestPerDay(signals);

        Assert.HasCount(4, kept);
        Assert.IsFalse(kept.Any(signal => signal.ReportId is 1 or 2), "同一天同一来源只认最后一份（报告 3）");
        Assert.IsTrue(kept.Any(signal => signal.ReportId == 3 && signal.IsCoordinator));
        Assert.IsTrue(kept.Any(signal => signal.ReportId == 3 && signal.Source == AnalystNames.Technical));
        Assert.IsTrue(kept.Any(signal => signal.AssetCode == "ETHUSDT"));
        Assert.IsTrue(kept.Any(signal => signal.ReportId == 5));
    }
}