using System.Globalization;
using static MarketAssistant.Applications.TrackRecord.TrackRecordFormat;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>
/// 一组信号的命中率汇总。已结算样本不足 <see cref="SignalStatistics.MinimumSamples"/> 条时只有计数，
/// 所有百分比（命中率、区间、收益、超额、目标价达成率）为 null——小样本的百分比只是噪声放大器。
/// </summary>
public sealed record HitRateSummary(
    int Settled,
    int Pending,
    int NoPriceData,
    int Hits,
    double? HitRate,
    double? IntervalLow,
    double? IntervalHigh,
    decimal? AverageNetReturn,
    decimal? AverageBenchmarkReturn,
    decimal? AverageExcessReturn,
    int TargetSamples,
    double? TargetReachedRate)
{
    /// <summary>报告页使用的单标的一句话战绩。</summary>
    public string SymbolSentence
    {
        get
        {
            var noData = NoPriceData > 0 ? $"，{NoPriceData} 次缺行情" : string.Empty;
            if (HitRate is not { } rate)
                return $"该标的综合评级信号：已结算 {Settled} 次，持有中 {Pending} 次{noData}；已结算不足 {SignalStatistics.MinimumSamples} 次，暂不显示命中率";

            var sentence = $"该标的近 {Settled} 次综合评级信号：命中率 {Percent(rate)}（95% 区间 {IntervalText}）";
            if (AverageBenchmarkReturn is { } benchmark && AverageExcessReturn is { } excess)
                sentence += $"，同期 BTC 持有平均 {SignedPercent(benchmark)}，平均超额 {SignedPercent(excess)}";
            return sentence + noData;
        }
    }

    private string IntervalText => IntervalLow is { } low && IntervalHigh is { } high ? $"{Percent(low)}–{Percent(high)}" : string.Empty;
}

/// <summary>战绩文案共用的数字格式：固定使用不变文化，百分号与正负号在任何系统区域设置下都一致。</summary>
internal static class TrackRecordFormat
{
    public static string Percent(double value) => value.ToString("0.0%", CultureInfo.InvariantCulture);

    public static string SignedPercent(decimal value) => value.ToString("+0.0%;-0.0%;0.0%", CultureInfo.InvariantCulture);
}

/// <summary>
/// 战绩统计（纯函数）：命中率与 Wilson 区间。
/// </summary>
/// <remarks>
/// 「AI 信号检验」页（按分析师汇总命中率、置信度校准、滚动命中率）已于 2026-12-02 移除，
/// 对应的 <c>Calibrate</c> / <c>Rolling</c> / <c>BuildAnalystRecord</c> 与三个展示 record 一并删除；
/// 现在只剩两条消费方：报告页的单标的战绩行（<see cref="HitRateSummary.SymbolSentence"/>）
/// 与雷达机会战绩共用的小样本阈值、Wilson 区间。
/// </remarks>
public static class SignalStatistics
{
    /// <summary>已结算样本下限；不足时只展示计数。</summary>
    public const int MinimumSamples = 30;

    public const double EvidenceWeakWidth = 0.20;

    private const double WilsonZ = 1.96;

    public static HitRateSummary Summarize(IReadOnlyCollection<SignalOutcome> outcomes)
    {
        var settled = outcomes.Where(outcome => outcome.Status == SignalOutcomeStatus.Settled).ToList();
        var pending = outcomes.Count(outcome => outcome.Status == SignalOutcomeStatus.Pending);
        var noPriceData = outcomes.Count(outcome => outcome.Status == SignalOutcomeStatus.NoPriceData);
        var hits = settled.Count(outcome => outcome.IsHit == true);

        double? hitRate = null;
        double? intervalLow = null;
        double? intervalHigh = null;
        decimal? averageNet = null;
        if (settled.Count >= MinimumSamples)
        {
            var interval = WilsonInterval(hits, settled.Count);
            hitRate = hits / (double)settled.Count;
            intervalLow = interval.Low;
            intervalHigh = interval.High;
            averageNet = settled.Average(outcome => outcome.NetReturn!.Value);
        }

        decimal? averageBenchmark = null;
        decimal? averageExcess = null;
        var benchmarked = settled.Where(outcome => outcome.ExcessReturn is not null).ToList();
        if (benchmarked.Count >= MinimumSamples)
        {
            averageBenchmark = benchmarked.Average(outcome => outcome.BenchmarkReturn!.Value);
            averageExcess = benchmarked.Average(outcome => outcome.ExcessReturn!.Value);
        }

        double? targetReachedRate = null;
        var withTarget = settled.Where(outcome => outcome.HadTarget).ToList();
        if (withTarget.Count >= MinimumSamples)
            targetReachedRate = withTarget.Count(outcome => outcome.TargetReached == true) / (double)withTarget.Count;

        return new HitRateSummary(
            settled.Count,
            pending,
            noPriceData,
            hits,
            hitRate,
            intervalLow,
            intervalHigh,
            averageNet,
            averageBenchmark,
            averageExcess,
            withTarget.Count,
            targetReachedRate);
    }

    /// <summary>Wilson 得分区间（95%）；比正态近似在小样本与极端比例下更可靠。</summary>
    public static (double Low, double High) WilsonInterval(int hits, int total)
    {
        var proportion = hits / (double)total;
        var zSquared = WilsonZ * WilsonZ;
        var denominator = 1 + zSquared / total;
        var center = (proportion + zSquared / (2 * total)) / denominator;
        var margin = WilsonZ * Math.Sqrt(proportion * (1 - proportion) / total + zSquared / (4.0 * total * total)) / denominator;
        return (Math.Max(0, center - margin), Math.Min(1, center + margin));
    }
}
