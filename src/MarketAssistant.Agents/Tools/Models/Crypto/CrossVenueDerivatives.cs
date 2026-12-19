using System.ComponentModel;
using System.Text.Json.Serialization;

namespace MarketAssistant.Agents.Tools.Models.Crypto;

[Description("同一币种在各个永续合约场所（如 Binance、OKX、Hyperliquid）的资金费率与持仓量对比")]
public class CrossVenueDerivatives
{
    [Description("基础币种，如 BTC")]
    public string Symbol { get; set; } = string.Empty;

    [Description("各场所数据。Status 为 NotListed 表示该场所按常规命名没有找到此合约；Failed 表示请求失败、数据未知，不能当作没有合约或费率为 0")]
    public List<VenueDerivativesQuote> Venues { get; set; } = [];

    [Description("有数据的场所中年化资金费率最高者与最低者之差（百分点）；结算周期已知的场所不足两个时为 null")]
    public decimal? AnnualizedFundingSpreadPercent { get; set; }

    [Description("年化资金费率最高的场所（与 AnnualizedFundingSpreadPercent 同口径）")]
    public string? HighestFundingVenue { get; set; }

    [Description("年化资金费率最低的场所（与 AnnualizedFundingSpreadPercent 同口径）")]
    public string? LowestFundingVenue { get; set; }

    [Description("有数据的场所的未平仓合约名义价值合计（USD，每份合约只计一次，不含失败或无合约的场所，不代表全市场）")]
    public decimal TotalOpenInterestUsd { get; set; }
}

[Description("单个场所的永续合约资金费率与持仓量")]
public class VenueDerivativesQuote
{
    [Description("场所名，如 Binance / OKX / Hyperliquid")]
    public string Venue { get; set; } = string.Empty;

    [Description("数据状态：Available 有数据；NotListed 没有该合约；Failed 请求失败")]
    public VenueDataStatus Status { get; set; }

    [Description("该场所实际使用的合约名（千倍合约如 1000PEPEUSDT、kPEPE）；仅 Available 时有值")]
    public string? Contract { get; set; }

    [Description("当期资金费率（%，一个结算周期的费率，正值多头付空头）。这是下次结算将使用的预测值，不是已结算的历史值")]
    public decimal? FundingRatePercent { get; set; }

    [Description("结算周期（小时）：Binance 随合约为 8/4/1，OKX 随合约，Hyperliquid 固定为 1")]
    public int? FundingIntervalHours { get; set; }

    [Description("下次资金费结算时间（UTC）；场所没有给出时为 null")]
    public DateTimeOffset? NextFundingTime { get; set; }

    [Description("年化资金费率（%）= 当期费率 × 8760 ÷ 结算周期，各场所周期不同，只有年化值才能直接比较；周期未知时为 null")]
    public decimal? AnnualizedFundingPercent { get; set; }

    [Description("标记价（USD，已折算为每 1 个币；千倍合约已除以 1000）")]
    public decimal? MarkPrice { get; set; }

    [Description("未平仓合约名义价值（USD，每份合约只计一次）；该场所暂无持仓数据时为 null")]
    public decimal? OpenInterestUsd { get; set; }

    [Description("失败原因，仅 Failed 时有值")]
    public string? Error { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<VenueDataStatus>))]
public enum VenueDataStatus
{
    Available,
    NotListed,
    Failed
}
