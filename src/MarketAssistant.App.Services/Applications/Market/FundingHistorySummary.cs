namespace MarketAssistant.Applications.Market;

/// <summary>
/// 某个场所合约近一段时间已结算的资金费率汇总。
/// </summary>
/// <param name="CumulativePercent">各次结算费率之和（%）：持有该场所永续多头需付出（空头收取）的累计资金费，与结算周期无关。</param>
/// <param name="SettlementCount">统计窗口内的结算次数。</param>
/// <param name="NegativeCount">其中费率为负（多头收取、空头支付）的次数，用来观察方向是否稳定。</param>
public sealed record FundingHistorySummary(decimal CumulativePercent, int SettlementCount, int NegativeCount);
