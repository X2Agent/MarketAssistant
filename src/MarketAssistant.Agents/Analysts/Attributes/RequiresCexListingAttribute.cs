namespace MarketAssistant.Agents.Analysts.Attributes;

/// <summary>
/// 标记该分析师的数据只在标的于中心化交易所（币安）上市时才成立（资金费率、持仓量、订单簿、逐笔成交等）。
/// 分析标的是 DEX 链上代币（没有币安交易对）时，工作流不运行它——这是“不适用”，不是运行失败。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RequiresCexListingAttribute : Attribute
{
}
