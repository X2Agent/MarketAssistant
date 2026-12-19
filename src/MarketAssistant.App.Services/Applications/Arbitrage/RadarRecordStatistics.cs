using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.TrackRecord;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 雷达机会战绩的统计口径（纯函数，无 IO、无时钟依赖），口径见 docs/backtest-metrics.md §七。
/// </summary>
public static class RadarRecordStatistics
{
    /// <summary>评估窗口天数；同一机会两次记录之间的最小间隔也是它，窗口首尾相接、互不重叠。</summary>
    public const int EvaluationDays = 7;

    public static readonly TimeSpan EvaluationWindow = TimeSpan.FromDays(EvaluationDays);

    private const decimal BasisPointsPerUnit = 10_000m;

    /// <summary>
    /// 窗口起点之后第一次结算最晚应出现的时间：三个场所的结算周期都不超过 8 小时（币安 1 / 4 / 8，OKX 1–8，Hyperliquid 1），
    /// 所以窗口里最早一次结算若距记录时刻超过它，说明窗口开头的结算没取到（历史被截断，或早于场所的历史保留期）。
    /// </summary>
    public static readonly TimeSpan MaxSettlementInterval = TimeSpan.FromHours(8);

    /// <summary>
    /// 用窗口 (createdAt, createdAt + 7 天] 内的已结算费率核对一条记录；起点不含，因为记录时刻已结算的那一次开仓者拿不到。
    /// 已实现毛收益 = (Σ 收取侧费率 − Σ 支付侧费率) × 10 000，期现类没有支付侧。
    /// 任一侧窗口内没有结算记为 NoData，不把“没有数据”当成 0 收益；窗口开头缺结算（数据被截断）同样记 NoData，
    /// 不拿残缺的数据算出一个会被永久写死的 Settled。
    /// </summary>
    /// <param name="pay">支付侧的已结算费率；期现类为 null。</param>
    public static RadarRecordEvaluation Evaluate(DateTimeOffset createdAt, IReadOnlyList<SettledFunding> income, IReadOnlyList<SettledFunding>? pay)
    {
        var incomeSettlements = InWindow(income, createdAt);
        var paySettlements = pay is null ? null : InWindow(pay, createdAt);
        if (!CoversWindowStart(incomeSettlements, createdAt) || (paySettlements is not null && !CoversWindowStart(paySettlements, createdAt)))
            return new RadarRecordEvaluation(RadarRecordStatus.NoData, null, incomeSettlements.Count);

        var realizedGrossBps = (incomeSettlements.Sum(item => item.Rate) - (paySettlements?.Sum(item => item.Rate) ?? 0m)) * BasisPointsPerUnit;
        return new RadarRecordEvaluation(RadarRecordStatus.Settled, realizedGrossBps, incomeSettlements.Count);
    }

    /// <summary>
    /// 汇总全部记录。毛收益为正与覆盖成本的判定取自 <see cref="RadarRecord.IsGrossPositive"/> 与
    /// <see cref="RadarRecord.CoversCost"/>；兑现率逐条取「已实现 ÷ 预期」，汇总取中位数。
    /// 已评估不足 30 条只有计数，不给任何百分比。
    /// </summary>
    public static RadarRecordSummary Summarize(IReadOnlyCollection<RadarRecord> records)
    {
        var settled = records.Where(record => record.Status == RadarRecordStatus.Settled).ToList();
        var grossPositive = settled.Count(record => record.IsGrossPositive);
        var costCovered = settled.Count(record => record.CoversCost);

        RateEstimate? grossPositiveRate = null;
        RateEstimate? costCoverageRate = null;
        decimal? medianRealization = null;
        if (settled.Count >= SignalStatistics.MinimumSamples)
        {
            grossPositiveRate = Estimate(grossPositive, settled.Count);
            costCoverageRate = Estimate(costCovered, settled.Count);
            medianRealization = Median(settled.Select(record => record.RealizationRatio!.Value));
        }

        return new RadarRecordSummary(
            settled.Count,
            records.Count(record => record.Status == RadarRecordStatus.Pending),
            records.Count(record => record.Status == RadarRecordStatus.NoData),
            grossPositive,
            costCovered,
            grossPositiveRate,
            costCoverageRate,
            medianRealization);
    }

    private static RateEstimate Estimate(int count, int total)
    {
        var interval = SignalStatistics.WilsonInterval(count, total);
        return new RateEstimate(count / (double)total, interval.Low, interval.High);
    }

    private static List<SettledFunding> InWindow(IReadOnlyList<SettledFunding> settled, DateTimeOffset createdAt)
    {
        var windowEnd = createdAt + EvaluationWindow;
        return [.. settled.Where(item => item.SettledAt > createdAt && item.SettledAt <= windowEnd)];
    }

    /// <summary>窗口里有结算，且最早一次出现在 <see cref="MaxSettlementInterval"/> 之内（开头没有被截断）。</summary>
    private static bool CoversWindowStart(List<SettledFunding> inWindow, DateTimeOffset createdAt) =>
        inWindow.Count > 0 && inWindow.Min(item => item.SettledAt) - createdAt <= MaxSettlementInterval;

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
