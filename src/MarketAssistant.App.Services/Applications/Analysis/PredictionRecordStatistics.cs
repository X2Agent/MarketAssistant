using static MarketAssistant.Applications.TrackRecord.TrackRecordFormat;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;

namespace MarketAssistant.Applications.Analysis;

/// <summary>
/// 预测市场决策记录的统计口径（纯函数，无 IO、无时钟依赖），口径见 docs/backtest-metrics.md §八。
/// </summary>
public static class PredictionRecordStatistics
{
    /// <summary>待核对记录的最短复查间隔：打开页面时只重新查询上次核对早于它的记录，避免每次都请求全部未结算市场。</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(6);

    private const decimal SmallEdge = 0.03m;

    private const decimal LargeEdge = 0.08m;

    private static readonly string[] BucketLabels = ["边际 < 3 个百分点", "边际 3–8 个百分点", "边际 ≥ 8 个百分点"];

    /// <summary>
    /// 汇总全部记录。只有「已结算且有唯一获胜方」「结论为低估或高估」「有市场报价」的记录进入计分；
    /// 定价合理与数据不足没有方向，不进样本。
    /// </summary>
    public static PredictionRecordSummary Summarize(IReadOnlyCollection<PredictionDecisionRecord> records) => new(
        records.Count(record => record.Status == PredictionRecordStatus.Pending),
        records.Count(record => record.Status == PredictionRecordStatus.NoWinner),
        Score(records, PredictionRecordSource.Analysis),
        Score(records, PredictionRecordSource.Scan));

    private static PredictionScorecard Score(IReadOnlyCollection<PredictionDecisionRecord> records, PredictionRecordSource source)
    {
        var resolved = records
            .Where(record => record.Entry.Source == source && record.Status == PredictionRecordStatus.Resolved)
            .ToList();
        var scored = resolved
            .Where(record => (record.Entry.Verdict is PredictionVerdict.Undervalued or PredictionVerdict.Overvalued)
                && record.Entry.ImpliedProbability is not null)
            .Select(record => Judge(record, record.WinningOutcomeIndex!.Value))
            .ToList();

        var hits = scored.Count(item => item.IsHit);
        var enough = scored.Count >= SignalStatistics.MinimumSamples;
        var returns = scored.Select(item => item.SimulatedReturn).OfType<decimal>().ToList();

        return new PredictionScorecard(
            resolved.Count,
            scored.Count,
            hits,
            enough ? Estimate(hits, scored.Count) : null,
            enough ? scored.Average(item => item.AiBrier) : null,
            enough ? scored.Average(item => item.MarketBrier) : null,
            enough ? Estimate(scored.Count(item => item.AiBrier < item.MarketBrier), scored.Count) : null,
            enough && returns.Count > 0 ? returns.Average() : null,
            [.. BucketLabels.Select((label, index) => Bucket(scored, label, index))]);
    }

    /// <summary>
    /// 对一条记录判分。Brier 以「被分析的 outcome 是否获胜」为真值，与结论方向无关；
    /// 命中则看方向：低估要求该 outcome 获胜，高估要求它落败。
    /// 模拟收益按二元市场等额成交：低估是以隐含价格买入该 outcome，高估等价于以「1 − 隐含价格」买入对面，胜为「1 ÷ 买入价 − 1」、负为 −1。
    /// 隐含价格为 0 或 1 时无法成交，这条记录不参与模拟收益。
    /// </summary>
    private static Scored Judge(PredictionDecisionRecord record, int winningOutcomeIndex)
    {
        var entry = record.Entry;
        var outcomeWon = winningOutcomeIndex == entry.OutcomeIndex;
        var undervalued = entry.Verdict == PredictionVerdict.Undervalued;
        var price = entry.ImpliedProbability!.Value;
        var truth = outcomeWon ? 1d : 0d;

        decimal? simulatedReturn = null;
        if (price is > 0 and < 1)
        {
            var boughtPrice = undervalued ? price : 1 - price;
            var won = undervalued == outcomeWon;
            simulatedReturn = won ? 1 / boughtPrice - 1 : -1;
        }

        var absoluteEdge = Math.Abs(entry.Edge ?? 0m);
        return new Scored(
            undervalued == outcomeWon,
            Math.Pow((double)entry.FairProbability - truth, 2),
            Math.Pow((double)price - truth, 2),
            simulatedReturn,
            absoluteEdge < SmallEdge ? 0 : absoluteEdge < LargeEdge ? 1 : 2);
    }

    private static PredictionEdgeBucket Bucket(List<Scored> scored, string label, int index)
    {
        var inBucket = scored.Where(item => item.Bucket == index).ToList();
        var hits = inBucket.Count(item => item.IsHit);
        return new PredictionEdgeBucket(label, inBucket.Count, hits, inBucket.Count >= SignalStatistics.MinimumSamples ? Estimate(hits, inBucket.Count) : null);
    }

    private static PredictionRateEstimate Estimate(int hits, int total)
    {
        var interval = SignalStatistics.WilsonInterval(hits, total);
        return new PredictionRateEstimate(hits / (double)total, interval.Low, interval.High);
    }

    private readonly record struct Scored(bool IsHit, double AiBrier, double MarketBrier, decimal? SimulatedReturn, int Bucket);
}
