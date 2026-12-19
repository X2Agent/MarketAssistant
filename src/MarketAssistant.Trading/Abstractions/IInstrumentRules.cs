namespace MarketAssistant.Trading.Abstractions;

/// <summary>
/// 合约下单规则。数量一律以基础币计：OKX 的「张」已按面值折成币，调用方不必知道场所的计量单位。
/// </summary>
/// <param name="QuantityStep">下单数量的步长，数量必须是它的整数倍</param>
/// <param name="MinQuantity">最小下单数量</param>
/// <param name="MinNotionalUsd">最小名义金额（USDT）；场所没有这条限制为 0</param>
public sealed record InstrumentRules(decimal QuantityStep, decimal MinQuantity, decimal MinNotionalUsd);

/// <summary>
/// 可选能力：查询某个交易对的下单规则。对冲两条腿的数量必须同时是两个场所步长的整数倍，
/// 预检据此对齐数量；新增场所实现它，对冲代码不需要认识场所。
/// </summary>
public interface IInstrumentRules
{
    /// <summary>查询规则。查不到（合约不存在、规则接口不可用）时抛出带原因的异常，调用方据此拒绝而不是猜测。</summary>
    Task<InstrumentRules> GetInstrumentRulesAsync(string instrumentSymbol, CancellationToken ct);
}
