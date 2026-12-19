using MarketAssistant.Applications.TrackRecord;
using static MarketAssistant.Applications.TrackRecord.TrackRecordFormat;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 评估状态：<see cref="Pending"/> 窗口未走完或取数失败待重试；<see cref="Settled"/> 已评估；
/// <see cref="NoData"/> 窗口走完但某一侧在窗口内没有任何已结算费率（如合约已下线）。
/// </summary>
public enum RadarRecordStatus
{
    Pending,

    Settled,

    NoData
}

/// <summary>
/// 雷达记下的一条资金费类机会，以及评估后的已结算资金费核对结果。
/// 预期值与实际值都按单腿名义本金折成 bps，且都是资金费这一项的毛值（不含基差漂移、手续费与滑点）。
/// </summary>
/// <param name="Key">机会键（<see cref="ArbitrageOpportunity.Key"/>），同一机会在窗口内只记一条。</param>
/// <param name="ExpectedGrossBps">记录时按当期费率外推的 7 天毛收益。</param>
/// <param name="CostBps">记录时的一次性往返成本，参与「覆盖成本」判定。</param>
/// <param name="CreatedAt">记录时刻（UTC）。</param>
/// <param name="RealizedGrossBps">窗口内已结算费率折成的毛收益；未评估或无数据为 null。</param>
/// <param name="SettlementCount">收取侧在窗口内的结算次数；未评估为 null。</param>
public sealed record RadarRecord(
    long Id,
    string Key,
    ArbitrageKind Kind,
    string Symbol,
    string Structure,
    OpportunityLeg IncomeLeg,
    OpportunityLeg? PayLeg,
    decimal ExpectedGrossBps,
    decimal CostBps,
    DateTimeOffset CreatedAt,
    RadarRecordStatus Status,
    decimal? RealizedGrossBps,
    int? SettlementCount)
{
    public DateTimeOffset WindowEnd => CreatedAt + RadarRecordStatistics.EvaluationWindow;

    /// <summary>已实现 ÷ 预期；未评估或无数据为 null。预期恒为正：只有净值为正的机会才会被记录。</summary>
    public decimal? RealizationRatio => RealizedGrossBps / ExpectedGrossBps;

    /// <summary>7 天已实现毛收益按参考持有期外推的值；未评估或无数据为 null。</summary>
    public decimal? ExtrapolatedGrossBps =>
        RealizedGrossBps * ArbitrageCostModel.ReferenceHoldingDays / RadarRecordStatistics.EvaluationDays;

    /// <summary>
    /// 已评估且已实现毛收益大于 0（费率方向在窗口内站住了）。不含成本，也不是“赚钱”；
    /// 汇总与页面行标签都取这里，判定只写这一处。
    /// </summary>
    public bool IsGrossPositive => Status == RadarRecordStatus.Settled && RealizedGrossBps > 0;

    /// <summary>
    /// 已评估且外推到参考持有期后盖过一次性成本，对应雷达自己「净值为正」的告警标准；
    /// 成本恒为正，所以覆盖成本的记录一定毛收益为正。汇总与页面行标签都取这里，判定只写这一处。
    /// </summary>
    public bool CoversCost => Status == RadarRecordStatus.Settled && ExtrapolatedGrossBps > CostBps;
}

/// <summary>一次评估的结果。</summary>
public sealed record RadarRecordEvaluation(RadarRecordStatus Status, decimal? RealizedGrossBps, int SettlementCount);

/// <summary>一个比例及其 Wilson 95% 区间。</summary>
public sealed record RateEstimate(double Rate, double Low, double High)
{
    /// <summary>区间宽度超过 20 个百分点时，这个比例还不足以支撑结论。</summary>
    public bool IsWeak => High - Low > SignalStatistics.EvidenceWeakWidth;

    public string RateText => Percent(Rate);

    public string IntervalText => $"{Percent(Low)}–{Percent(High)}";
}

/// <summary>
/// 雷达机会战绩的汇总。已评估样本不足 <see cref="SignalStatistics.MinimumSamples"/> 条时只有计数，
/// 两个比例与兑现率都为 null——小样本的百分比只是噪声放大器。
/// 这里不叫“命中率”：信号战绩的命中是扣费后净收益大于 0，与雷达只核对资金费毛值的口径不可比。
/// </summary>
/// <param name="GrossPositive">已评估里已实现毛收益大于 0 的条数。</param>
/// <param name="CostCovered">已评估里外推到参考持有期后盖过一次性成本的条数。</param>
/// <param name="GrossPositiveRate">毛收益为正率；样本不足时为 null。</param>
/// <param name="CostCoverageRate">覆盖成本率；样本不足时为 null。</param>
/// <param name="MedianRealization">逐条「已实现 ÷ 预期」的中位数；样本不足时为 null。</param>
public sealed record RadarRecordSummary(
    int Settled,
    int Pending,
    int NoData,
    int GrossPositive,
    int CostCovered,
    RateEstimate? GrossPositiveRate,
    RateEstimate? CostCoverageRate,
    decimal? MedianRealization)
{
    public int Total => Settled + Pending + NoData;

    public bool HasEnoughSamples => GrossPositiveRate is not null;

    /// <summary>任一比例的区间过宽，都说明样本还不足以下结论。</summary>
    public bool IsEvidenceWeak => GrossPositiveRate?.IsWeak == true || CostCoverageRate?.IsWeak == true;

    public string HeadlineText => GrossPositiveRate is { } rate
        ? rate.RateText
        : $"{Settled}/{SignalStatistics.MinimumSamples}";

    public string HeadlineCaption => GrossPositiveRate is { } rate
        ? $"毛收益为正率 · 已评估 {Settled} 条 · 95% 区间 {rate.IntervalText}"
        : $"已评估 {Settled} 条，不足 {SignalStatistics.MinimumSamples} 条，暂不显示毛收益为正率与覆盖成本率";

    public string CountsText => $"已评估 {Settled} · 待评估 {Pending}" + (NoData > 0 ? $" · 无数据 {NoData}" : string.Empty);

    /// <summary>覆盖成本率一行：把 7 天实际外推到参考持有期，再与一次性成本比。</summary>
    public string CostCoverageText => CostCoverageRate is { } rate
        ? $"覆盖成本率 {rate.RateText}（95% 区间 {rate.IntervalText}）：7 天实际外推到 {ArbitrageCostModel.ReferenceHoldingDays:0} 天后盖过一次性成本，对应雷达「净值为正」的告警标准"
        : string.Empty;

    public string RealizationText => MedianRealization is { } ratio
        ? $"兑现率中位数 {Percent((double)ratio)}（已实现 ÷ 预期）"
        : string.Empty;
}

/// <summary>
/// 雷达页「战绩」分段的雷达机会战绩：汇总、已评估与待评估两组记录，以及本次刷新的评估情况。
/// 两组分开取，是因为 7 天内新记录常多于一张卡的容量，混在一起会让已评估的记录永远排不进列表。
/// </summary>
/// <param name="Evaluated">已评估（含「无数据」）的记录，窗口结束时间新到旧，最多 <see cref="RadarRecordService.RecentLimit"/> 条。</param>
/// <param name="Pending">待评估的记录，最先到期的在前，最多 <see cref="RadarRecordService.RecentLimit"/> 条；总数见 <see cref="RadarRecordSummary.Pending"/>。</param>
/// <param name="NewlyEvaluated">本次刷新新评估（含「无数据」）的条数；到期记录评估后即落库，所以再次刷新通常为 0。</param>
/// <param name="EvaluationFailures">窗口已走完、本次取数失败而保持待评估的条数；不是「没有数据」。</param>
public sealed record RadarRecordOverview(
    RadarRecordSummary Summary,
    IReadOnlyList<RadarRecord> Evaluated,
    IReadOnlyList<RadarRecord> Pending,
    int NewlyEvaluated,
    int EvaluationFailures);
