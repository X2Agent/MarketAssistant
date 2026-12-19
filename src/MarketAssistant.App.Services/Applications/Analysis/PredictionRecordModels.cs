using static MarketAssistant.Applications.TrackRecord.TrackRecordFormat;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;

namespace MarketAssistant.Applications.Analysis;

/// <summary>决策记录的来源：单 outcome 深度分析，或事件级扫描（每个市场只评估第一个 outcome）。</summary>
public enum PredictionRecordSource
{
    Analysis,

    Scan
}

/// <summary>
/// 核对状态：<see cref="Pending"/> 尚未结算，或上次结算查询失败待重试；
/// <see cref="Resolved"/> 已结算且有唯一获胜方；<see cref="NoWinner"/> 已结算但没有唯一获胜方（如双方各赔一半）。
/// </summary>
public enum PredictionRecordStatus
{
    Pending,

    Resolved,

    NoWinner
}

/// <summary>
/// 一次 AI 判断在产生时刻已知的内容，是写库前的形态。隐含概率取模型引用的市场报价，没有时退回页面给出的当前价格。
/// </summary>
/// <param name="Note">单 outcome 分析的建议，或扫描行的备注。</param>
public sealed record PredictionDecisionEntry(
    PredictionRecordSource Source,
    string EventId,
    string EventSlug,
    string EventTitle,
    string MarketId,
    string MarketQuestion,
    int OutcomeIndex,
    string OutcomeName,
    string OutcomeId,
    decimal? ImpliedProbability,
    decimal FairProbability,
    decimal? Edge,
    PredictionVerdict Verdict,
    float Confidence,
    string Note,
    string ProviderId,
    string ModelId)
{
    public static PredictionDecisionEntry FromAnalysis(
        PredictionAnalysisRequest request,
        PredictionAnalysisResult result,
        PredictionAnalysisRun<PredictionAnalysisResult> run) => new(
        PredictionRecordSource.Analysis,
        request.EventId,
        request.EventSlug,
        request.EventTitle,
        request.MarketId,
        request.MarketQuestion,
        request.OutcomeIndex,
        request.OutcomeName,
        request.OutcomeId,
        result.MarketImpliedProbability ?? request.OutcomePrice,
        result.EstimatedFairProbability,
        EffectiveEdge(result.Edge, result.MarketImpliedProbability ?? request.OutcomePrice, result.EstimatedFairProbability),
        result.Verdict,
        result.ConfidencePercentage,
        result.Recommendation,
        run.ProviderId,
        run.ModelId);

    public static PredictionDecisionEntry FromScan(
        PredictionEventScanRequest request,
        PredictionScanMarketInput input,
        PredictionMarketScanItem item,
        PredictionAnalysisRun<PredictionEventScanResult> run) => new(
        PredictionRecordSource.Scan,
        request.EventId,
        request.EventSlug,
        request.EventTitle,
        input.MarketId,
        input.MarketQuestion,
        input.OutcomeIndex,
        input.OutcomeName,
        input.OutcomeId,
        item.MarketImpliedProbability ?? input.OutcomePrice,
        item.EstimatedFairProbability,
        EffectiveEdge(item.Edge, item.MarketImpliedProbability ?? input.OutcomePrice, item.EstimatedFairProbability),
        item.Verdict,
        item.ConfidencePercentage,
        item.Note,
        run.ProviderId,
        run.ModelId);

    /// <summary>模型省略边际时按「合理概率 − 市场隐含概率」补齐，与页面展示的反推值一致；没有报价时无从计算。</summary>
    private static decimal? EffectiveEdge(decimal? edge, decimal? impliedProbability, decimal fairProbability) =>
        edge ?? (impliedProbability is { } price ? fairProbability - price : null);
}

/// <summary>
/// 一条决策记录：AI 判断的内容，以及结算核对的结果。
/// </summary>
/// <param name="LastCheckedAt">最近一次向结算接口核对的时刻；未结算的记录按此时间决定何时再查。</param>
/// <param name="WinningOutcomeIndex">获胜 outcome 的序号；未结算或没有唯一获胜方时为 null。</param>
public sealed record PredictionDecisionRecord(
    long Id,
    DateTimeOffset CreatedAt,
    PredictionRecordStatus Status,
    DateTimeOffset LastCheckedAt,
    DateTimeOffset? ResolvedAt,
    int? WinningOutcomeIndex,
    PredictionDecisionEntry Entry);

/// <summary>一个比例及其 Wilson 95% 区间。</summary>
public sealed record PredictionRateEstimate(double Rate, double Low, double High)
{
    public string RateText => Percent(Rate);

    public string IntervalText => $"{Percent(Low)}–{Percent(High)}";
}

/// <summary>按边际绝对值划出的一档记录的命中情况。</summary>
public sealed record PredictionEdgeBucket(string Label, int Scored, int Hits, PredictionRateEstimate? HitRate);

/// <summary>
/// 一个来源（单 outcome 分析或事件扫描）的已结算计分结果。计分样本不足 <see cref="SignalStatistics.MinimumSamples"/> 条时只有计数，
/// 命中率、Brier 与模拟收益都为 null——小样本的百分比只是噪声放大器。
/// </summary>
/// <param name="Resolved">该来源已结算且有唯一获胜方的记录数。</param>
/// <param name="Scored">其中结论有方向（低估 / 高估）且有市场报价、进入计分的条数。</param>
/// <param name="Hits">计分样本里方向与结算结果一致的条数。</param>
/// <param name="AiBrier">计分样本上 AI 合理概率的平均 Brier 分数，越低越准。</param>
/// <param name="MarketBrier">同一批样本上市场隐含概率的平均 Brier 分数。</param>
/// <param name="BetterThanMarketRate">AI 的 Brier 分数低于市场隐含概率的条数占比。</param>
/// <param name="AverageSimulatedReturn">等额按结论方向成交的模拟收益率均值，不计手续费与滑点。</param>
public sealed record PredictionScorecard(
    int Resolved,
    int Scored,
    int Hits,
    PredictionRateEstimate? HitRate,
    double? AiBrier,
    double? MarketBrier,
    PredictionRateEstimate? BetterThanMarketRate,
    decimal? AverageSimulatedReturn,
    IReadOnlyList<PredictionEdgeBucket> EdgeBuckets)
{
    public int Unscored => Resolved - Scored;

    public string DetailText => Scored < SignalStatistics.MinimumSamples
        ? $"已结算 {Scored} 条进入计分，不足 {SignalStatistics.MinimumSamples} 条，暂不显示命中率、Brier 与模拟收益"
        + (Unscored > 0 ? $"；另有 {Unscored} 条结论为定价合理或数据不足，不计分" : string.Empty)
        : $"方向命中 {HitRate!.RateText}（95% 区间 {HitRate.IntervalText}） · Brier：AI {AiBrier:0.000}、市场 {MarketBrier:0.000}，"
            + $"AI 更接近 {BetterThanMarketRate!.RateText} · 等额模拟收益均值 {SignedPercent(AverageSimulatedReturn!.Value)}"
            + (Unscored > 0 ? $" · 另有 {Unscored} 条不计分" : string.Empty);

    public string BucketsText => string.Join(" · ", EdgeBuckets.Select(bucket => bucket.Scored == 0
        ? string.Empty
        : bucket.Label + $"：命中 {bucket.Hits}/{bucket.Scored}"
            + (bucket.HitRate is { } rate ? $"（95% 区间 {rate.IntervalText}）" : string.Empty)));
}

/// <summary>
/// 全部决策记录的汇总：待核对与无唯一获胜方的条数，以及单 outcome 分析、事件扫描各自的计分结果。
/// 两个来源分开统计，因为扫描只评估每个市场的第一个 outcome，与用户点选 outcome 的深度分析口径不同。
/// </summary>
public sealed record PredictionRecordSummary(
    int Pending,
    int NoWinner,
    PredictionScorecard OutcomeAnalysis,
    PredictionScorecard EventScan)
{
    public int Total => Pending + NoWinner + OutcomeAnalysis.Resolved + EventScan.Resolved;

    public bool HasRecords => Total > 0;

    public string CountsText => $"历史判断 {Total} 条 · 已结算 {OutcomeAnalysis.Resolved + EventScan.Resolved} · 待核对 {Pending}"
        + (NoWinner > 0 ? $" · 无唯一获胜方 {NoWinner}" : string.Empty);
}
