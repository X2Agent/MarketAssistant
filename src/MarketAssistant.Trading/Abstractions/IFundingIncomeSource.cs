namespace MarketAssistant.Trading.Abstractions;

/// <summary>一笔已结算的资金费：收取为正、支付为负，以 USDT 计。</summary>
public readonly record struct FundingPayment(DateTimeOffset SettledAt, decimal AmountUsd);

/// <summary>
/// 可选能力：查询账户在某个永续合约上实际收付的资金费流水。
/// 只有持仓期间才有流水，所以它是对冲记账的权威来源，比「公开费率 × 持仓量」的估算准确。
/// 新增场所实现它即可被对冲组记账，记账代码不需要认识场所；没有这项能力的场所，对冲组的净盈亏不含资金费。
/// </summary>
public interface IFundingIncomeSource
{
    /// <summary>
    /// 结算时间不早于 <paramref name="since"/> 的资金费流水，按时间升序。
    /// 返回的必须是自 <paramref name="since"/> 起<b>连续的一段</b>：交易所分页限制只让取到前面一部分时，返回前面那部分即可
    /// （调用方据最后一条推进水位，下一轮从那里继续），但不能漏掉中间的。
    /// 取不到（接口失败）时抛出带原因的异常，不要返回空表——「没有流水」与「没取到」必须能区分。
    /// </summary>
    Task<IReadOnlyList<FundingPayment>> GetFundingIncomeAsync(string instrumentSymbol, DateTimeOffset since, CancellationToken ct);
}
