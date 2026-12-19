namespace MarketAssistant.DataProviders.Derivatives;

/// <summary>
/// Hyperliquid 永续合约当前状态。
/// </summary>
/// <param name="Name">合约名；千倍合约带小写 k 前缀（如 kPEPE），标记价与持仓量均以千枚为单位。</param>
/// <param name="HourlyFundingRate">当期资金费率（小数）。Hyperliquid 每小时结算一次，该值即一小时的费率。</param>
/// <param name="OpenInterest">未平仓合约数量（合约单位，单边）。</param>
/// <param name="MarkPrice">标记价（USD，合约单位）。</param>
public sealed record HyperliquidPerpContext(string Name, decimal HourlyFundingRate, decimal OpenInterest, decimal MarkPrice)
{
    public decimal OpenInterestUsd => OpenInterest * MarkPrice;
}

/// <summary>Hyperliquid 一次已结算的资金费率（每小时一条，费率即该小时的费率，小数）。</summary>
public sealed record HyperliquidFundingRecord(decimal FundingRate, long Time);
