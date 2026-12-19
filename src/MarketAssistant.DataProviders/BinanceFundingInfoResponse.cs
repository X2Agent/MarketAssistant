using System.Text.Json.Serialization;

namespace MarketAssistant.DataProviders;

/// <summary>
/// 币安 <c>/fapi/v1/fundingInfo</c> 的一项：只列出调整过资金费率上下限或结算周期的合约。
/// <see cref="FundingIntervalHours"/> 是该合约当前的结算周期（小时），是周期的权威来源，
/// 不必再用“下次结算时间 − 最近一次结算时间”推算。
/// </summary>
public class BinanceFundingInfoResponse
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("fundingIntervalHours")]
    public int FundingIntervalHours { get; set; }
}
