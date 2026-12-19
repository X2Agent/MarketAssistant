using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Analysis;

namespace TestMarketAssistant.Application;

/// <summary>
/// 预测市场决策记录统计口径的单元测试（纯函数）：方向命中跟随结论、定价合理与数据不足不进样本、
/// 两个来源分开统计、待核对与无唯一获胜方只计数、小样本只给计数、Brier 与模拟收益的计算、按边际分档。
/// 口径见 docs/backtest-metrics.md §八。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PredictionRecordStatisticsTest
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static PredictionDecisionRecord Record(
        PredictionVerdict verdict,
        int? winningOutcomeIndex,
        PredictionRecordStatus status = PredictionRecordStatus.Resolved,
        decimal implied = 0.5m,
        decimal fair = 0.7m,
        decimal? edge = null,
        PredictionRecordSource source = PredictionRecordSource.Analysis) =>
        new(
            Id: 1,
            CreatedAt: CreatedAt,
            Status: status,
            LastCheckedAt: CreatedAt,
            ResolvedAt: status == PredictionRecordStatus.Pending ? null : CreatedAt,
            WinningOutcomeIndex: winningOutcomeIndex,
            Entry: new PredictionDecisionEntry(
                source,
                "770451",
                "fed-decision",
                "Fed Decision in January?",
                "0xabc",
                "Will the Fed cut rates?",
                0,
                "Yes",
                "token-1",
                implied,
                fair,
                edge ?? fair - implied,
                verdict,
                60f,
                "研究性建议，不构成投资建议。",
                "Test",
                "test-model"));

    private static List<PredictionDecisionRecord> Resolved(int count, PredictionVerdict verdict, int winner) =>
        [.. Enumerable.Range(0, count).Select(_ => Record(verdict, winner))];

    [TestMethod]
    public void Summarize_DirectionFollowsTheVerdict()
    {
        List<PredictionDecisionRecord> records =
        [
            Record(PredictionVerdict.Undervalued, 0),
            Record(PredictionVerdict.Undervalued, 1),
            Record(PredictionVerdict.Overvalued, 1),
            Record(PredictionVerdict.Overvalued, 0),
        ];

        var summary = PredictionRecordStatistics.Summarize(records);

        Assert.AreEqual(4, summary.OutcomeAnalysis.Scored);
        Assert.AreEqual(2, summary.OutcomeAnalysis.Hits, "低估要求该 outcome 获胜，高估要求它落败");
        Assert.AreEqual(0, summary.Pending);
    }

    [TestMethod]
    public void Summarize_FairAndInsufficientData_AreNotScored()
    {
        List<PredictionDecisionRecord> records =
        [
            Record(PredictionVerdict.Fair, 0),
            Record(PredictionVerdict.Fair, 1),
            Record(PredictionVerdict.InsufficientData, 0),
            Record(PredictionVerdict.Undervalued, 0),
        ];

        var summary = PredictionRecordStatistics.Summarize(records);

        Assert.AreEqual(4, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(1, summary.OutcomeAnalysis.Scored);
        Assert.AreEqual(3, summary.OutcomeAnalysis.Unscored, "定价合理与数据不足没有方向，不进样本");
    }

    [TestMethod]
    public void Summarize_AnalysisAndScan_AreScoredSeparately()
    {
        List<PredictionDecisionRecord> records =
        [
            Record(PredictionVerdict.Undervalued, 0),
            Record(PredictionVerdict.Undervalued, 0, source: PredictionRecordSource.Scan),
            Record(PredictionVerdict.Overvalued, 0, source: PredictionRecordSource.Scan),
        ];

        var summary = PredictionRecordStatistics.Summarize(records);

        Assert.AreEqual(1, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(2, summary.EventScan.Resolved);
        Assert.AreEqual(1, summary.EventScan.Hits);
        Assert.AreEqual(3, summary.Total);
    }

    [TestMethod]
    public void Summarize_PendingAndNoWinner_AreCountedButNotScored()
    {
        List<PredictionDecisionRecord> records =
        [
            Record(PredictionVerdict.Undervalued, null, PredictionRecordStatus.Pending),
            Record(PredictionVerdict.Undervalued, null, PredictionRecordStatus.Pending),
            Record(PredictionVerdict.Undervalued, null, PredictionRecordStatus.NoWinner),
        ];

        var summary = PredictionRecordStatistics.Summarize(records);

        Assert.AreEqual(2, summary.Pending);
        Assert.AreEqual(1, summary.NoWinner);
        Assert.AreEqual(0, summary.OutcomeAnalysis.Resolved);
        Assert.IsTrue(summary.HasRecords);
        Assert.Contains("历史判断 3 条", summary.CountsText);
        Assert.Contains("待核对 2", summary.CountsText);
        Assert.Contains("无唯一获胜方 1", summary.CountsText);
    }

    [TestMethod]
    public void Summarize_BelowMinimumSamples_OnlyCountsAndNeverPrintsAPercentSign()
    {
        var summary = PredictionRecordStatistics.Summarize(Resolved(29, PredictionVerdict.Undervalued, 0));

        Assert.AreEqual(29, summary.OutcomeAnalysis.Scored);
        Assert.IsNull(summary.OutcomeAnalysis.HitRate);
        Assert.IsNull(summary.OutcomeAnalysis.AiBrier);
        Assert.IsNull(summary.OutcomeAnalysis.MarketBrier);
        Assert.IsNull(summary.OutcomeAnalysis.BetterThanMarketRate);
        Assert.IsNull(summary.OutcomeAnalysis.AverageSimulatedReturn);
        Assert.IsFalse(summary.OutcomeAnalysis.DetailText.Contains('%'), "小样本的百分比只是噪声放大器");
        Assert.Contains("不足 30 条", summary.OutcomeAnalysis.DetailText);
        Assert.IsFalse(summary.OutcomeAnalysis.BucketsText.Contains('%'));
        Assert.IsTrue(summary.OutcomeAnalysis.EdgeBuckets.All(bucket => bucket.HitRate is null));
    }

    [TestMethod]
    public void Summarize_AtMinimumSamples_GivesHitRateBrierAndSimulatedReturn()
    {
        List<PredictionDecisionRecord> records =
        [
            .. Resolved(15, PredictionVerdict.Undervalued, 0),
            .. Resolved(15, PredictionVerdict.Undervalued, 1),
        ];

        var summary = PredictionRecordStatistics.Summarize(records);
        var scorecard = summary.OutcomeAnalysis;

        Assert.AreEqual(0.5, scorecard.HitRate!.Rate, 1e-9);
        Assert.AreEqual(0.29, scorecard.AiBrier!.Value, 1e-9, "胜：(1 − 0.7)² = 0.09；负：0.7² = 0.49；均值 0.29");
        Assert.AreEqual(0.25, scorecard.MarketBrier!.Value, 1e-9, "隐含概率 0.5 时无论胜负都是 0.25");
        Assert.AreEqual(0.5, scorecard.BetterThanMarketRate!.Rate, 1e-9, "只有获胜的那一半，AI 的分数比市场更接近");
        Assert.AreEqual(0m, scorecard.AverageSimulatedReturn!.Value, "15 次 +100% 与 15 次 −100% 相抵");
        Assert.IsTrue(scorecard.DetailText.Contains('%'));
    }

    [TestMethod]
    public void Summarize_SimulatedReturn_BuysTheOppositeSideWhenOvervalued()
    {
        PredictionDecisionRecord Overvalued(int winner) =>
            Record(PredictionVerdict.Overvalued, winner, implied: 0.8m, fair: 0.6m);
        List<PredictionDecisionRecord> records =
        [
            Overvalued(1),
            .. Enumerable.Range(0, 29).Select(_ => Overvalued(0)),
        ];

        var scorecard = PredictionRecordStatistics.Summarize(records).OutcomeAnalysis;

        Assert.AreEqual(1, scorecard.Hits, "高估：该 outcome 落败才算命中");
        Assert.AreEqual((4m - 29 * 1m) / 30m, scorecard.AverageSimulatedReturn!.Value,
            "命中一次按 1 ÷ (1 − 0.8) − 1 = 400% 计算，其余 29 次各亏 100%");
    }

    [TestMethod]
    public void Summarize_SimulatedReturn_SkipsPricesThatCannotBeTraded()
    {
        List<PredictionDecisionRecord> records =
        [
            .. Resolved(30, PredictionVerdict.Undervalued, 0).Select(record => record with
            {
                Entry = record.Entry with { ImpliedProbability = 1m, Edge = -0.3m }
            }),
        ];

        var scorecard = PredictionRecordStatistics.Summarize(records).OutcomeAnalysis;

        Assert.AreEqual(30, scorecard.Scored);
        Assert.IsNull(scorecard.AverageSimulatedReturn, "隐含价格为 1 时无法成交，不参与模拟收益");
        Assert.IsNotNull(scorecard.HitRate);
    }

    [TestMethod]
    public void Summarize_EdgeBuckets_SplitByAbsoluteEdge()
    {
        List<PredictionDecisionRecord> records =
        [
            Record(PredictionVerdict.Undervalued, 0, edge: 0.02m),
            Record(PredictionVerdict.Undervalued, 0, edge: 0.03m),
            Record(PredictionVerdict.Overvalued, 0, edge: -0.08m),
            Record(PredictionVerdict.Overvalued, 0, edge: -0.10m),
        ];

        var buckets = PredictionRecordStatistics.Summarize(records).OutcomeAnalysis.EdgeBuckets;

        Assert.HasCount(3, buckets);
        Assert.AreEqual(1, buckets[0].Scored, "边际 2 个百分点落在 < 3 档");
        Assert.AreEqual(1, buckets[1].Scored, "边际 3 个百分点落在 3–8 档（下界含）");
        Assert.AreEqual(2, buckets[2].Scored, "边际 8 个百分点落在 ≥ 8 档（下界含）");
        Assert.IsTrue(buckets.All(bucket => bucket.HitRate is null));
    }

    [TestMethod]
    public void FromAnalysis_MissingEdge_IsDerivedFromTheImpliedPrice()
    {
        var request = new PredictionAnalysisRequest
        {
            EventId = "770451",
            EventSlug = "fed-decision",
            EventTitle = "Fed Decision in January?",
            MarketId = "0xabc",
            MarketQuestion = "Will the Fed cut rates?",
            OutcomeIndex = 0,
            OutcomeName = "Yes",
            OutcomeId = "token-1",
            OutcomePrice = 0.5m
        };
        var result = new PredictionAnalysisResult
        {
            MarketImpliedProbability = 0.5m,
            EstimatedFairProbability = 0.7m,
            Verdict = PredictionVerdict.Undervalued
        };
        var run = new PredictionAnalysisRun<PredictionAnalysisResult>(result, "Test", "test-model");

        var entry = PredictionDecisionEntry.FromAnalysis(request, result, run);

        Assert.AreEqual(0.2m, entry.Edge, "模型省略边际时，记录里的边际应与页面展示的反推值一致，否则分档会把它当成 0");
    }
}
