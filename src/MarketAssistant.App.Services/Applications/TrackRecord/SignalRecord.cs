using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>
/// 信号方向。观望 / 持有没有可检验的方向断言，不产生方向。
/// </summary>
public enum SignalDirection
{
    Long,
    Short
}

/// <summary>
/// 一条可被未来价格检验的信号（signals 旁表的一行）。字段全部扁平，原文通过 <see cref="ReportId"/> 回查 reports。
/// </summary>
/// <param name="ReportId">所属报告 ID。</param>
/// <param name="AssetCode">标的代码；虚拟币已规范为币安交易对格式（如 BTCUSDT），其余市场保持报告原值。</param>
/// <param name="MarketType">报告所属市场；该字段上线前归档的历史报告为 null（未知），不得由代码反推。</param>
/// <param name="CreatedAt">信号产生时刻（UTC）。</param>
/// <param name="Source">信号来源：协调分析师（<see cref="AnalystNames.Coordinator"/>）或分析师 ASCII 名。</param>
/// <param name="Rating">投资评级；分析师未给出时为 null。</param>
/// <param name="Operation">操作建议；仅在没有评级时用于推断方向。</param>
/// <param name="Confidence">置信度（0-100）；未给出时为 null，不进置信度分桶。</param>
/// <param name="Horizon">结论周期；分析师未给出时为 null，评估时回落到 <paramref name="ReportHorizon"/>。</param>
/// <param name="ReportHorizon">同一份报告里协调分析师给出的周期，作为分析师周期缺失时的回落值。</param>
/// <param name="TargetPriceLow">目标价区间下沿。</param>
/// <param name="TargetPriceHigh">目标价区间上沿。</param>
/// <param name="StopLossPrice">止损价。</param>
public sealed record SignalRecord(
    long ReportId,
    string AssetCode,
    MarketType? MarketType,
    DateTime CreatedAt,
    string Source,
    InvestmentRating? Rating,
    OperationRecommendation? Operation,
    float? Confidence,
    Duration? Horizon,
    Duration ReportHorizon,
    decimal? TargetPriceLow,
    decimal? TargetPriceHigh,
    decimal? StopLossPrice)
{
    public bool IsCoordinator => Source == AnalystNames.Coordinator;

    /// <summary>
    /// 评级优先；没有评级时才看操作建议（市场情绪分析师只给操作）。评级为持有就是明确的"无方向"，不再回落到操作。
    /// </summary>
    public SignalDirection? Direction => Rating is { } rating
        ? rating switch
        {
            InvestmentRating.StrongBuy or InvestmentRating.Buy => SignalDirection.Long,
            InvestmentRating.Reduce or InvestmentRating.Sell or InvestmentRating.StrongSell => SignalDirection.Short,
            _ => null
        }
        : Operation switch
        {
            OperationRecommendation.Buy => SignalDirection.Long,
            OperationRecommendation.Sell => SignalDirection.Short,
            _ => null
        };

    public Duration EffectiveHorizon => Horizon ?? ReportHorizon;

    /// <summary>目标价取区间中值（与协调分析师 <c>TargetPriceValue</c> 的口径一致）；只有单边时取该值。</summary>
    public decimal? TargetPrice => (TargetPriceLow, TargetPriceHigh) switch
    {
        ({ } low, { } high) => (low + high) / 2,
        ({ } low, null) => low,
        (null, { } high) => high,
        _ => null
    };
}
