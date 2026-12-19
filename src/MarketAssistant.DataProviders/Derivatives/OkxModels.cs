using System.Text.Json.Serialization;

namespace MarketAssistant.DataProviders.Derivatives;

/// <summary>
/// OKX v5 通用响应外壳。错误不走 HTTP 状态码，而是 HTTP 200 + <c>code</c> 非 "0"；
/// <c>code</c> 设为必填，避免非 OKX 的 200 响应（如网关页）被当成成功。
/// </summary>
public sealed class OkxResponse<TItem>
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("msg")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("data")]
    public List<TItem> Data { get; init; } = [];
}

/// <summary>OKX USDT 本位永续的合约规格（只取用到的字段）。</summary>
public sealed class OkxSwapInstrument
{
    [JsonPropertyName("instId")]
    public required string InstrumentId { get; init; }

    /// <summary>合约状态：live 为在列；suspend / preopen / expired 等不应参与比较。</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>合约面值数量（与 <see cref="ContractValueCurrency"/> 同币种）。</summary>
    [JsonPropertyName("ctVal")]
    public decimal ContractValue { get; init; }

    /// <summary>合约面值的币种，如 PEPE、BTC。</summary>
    [JsonPropertyName("ctValCcy")]
    public string ContractValueCurrency { get; init; } = string.Empty;

    /// <summary>合约面值乘数，通常为 1。</summary>
    [JsonPropertyName("ctMult")]
    public decimal ContractMultiplier { get; init; }

    /// <summary>下单数量步长（单位：张）：下单张数必须是它的整数倍。</summary>
    [JsonPropertyName("lotSz")]
    public decimal LotSize { get; init; }

    /// <summary>价格步长：限价与条件单的触发价必须是它的整数倍。</summary>
    [JsonPropertyName("tickSz")]
    public decimal TickSize { get; init; }

    /// <summary>最小下单数量（单位：张）。</summary>
    [JsonPropertyName("minSz")]
    public decimal MinSize { get; init; }
}

/// <summary>
/// OKX 持仓量。与 Binance / Hyperliquid 可比的是 <c>oiUsd</c>（已是名义美元，单边口径）——
/// <c>oi</c> 是合约张数、<c>oiCcy</c> 是币数，都不能直接跨场所比较。
/// </summary>
public sealed class OkxOpenInterest
{
    [JsonPropertyName("instId")]
    public required string InstrumentId { get; init; }

    [JsonPropertyName("oiUsd")]
    public decimal OpenInterestUsd { get; init; }

    [JsonPropertyName("ts")]
    public required string Timestamp { get; init; }
}

/// <summary>
/// OKX 当期资金费率。字段语义（实测 2026-12-01）：
/// <c>fundingRate</c> 是下一次结算将使用的当期预测值；<c>settFundingRate</c> 是上一次已结算的实际值；
/// 结算周期 = <c>nextFundingTime</c> − <c>fundingTime</c>（毫秒差值折算小时）。
/// </summary>
public sealed class OkxFundingRate
{
    [JsonPropertyName("instId")]
    public required string InstrumentId { get; init; }

    /// <summary>当期资金费率（小数，非百分比）。正值表示多头付给空头。</summary>
    [JsonPropertyName("fundingRate")]
    public decimal FundingRate { get; init; }

    /// <summary>本次结算时刻（毫秒）。</summary>
    [JsonPropertyName("fundingTime")]
    public required string FundingTime { get; init; }

    /// <summary>下次结算时刻（毫秒）；与 <see cref="FundingTime"/> 的差值即结算周期。</summary>
    [JsonPropertyName("nextFundingTime")]
    public string NextFundingTime { get; init; } = string.Empty;

    /// <summary>上一次已结算的实际费率（小数）；空串表示无值。</summary>
    [JsonPropertyName("settFundingRate")]
    public string SettledFundingRate { get; init; } = string.Empty;
}

/// <summary>OKX 一次已结算的资金费率（接口未保证排序，调用方按时间自行排序）。</summary>
public sealed class OkxFundingHistoryRecord
{
    [JsonPropertyName("instId")]
    public required string InstrumentId { get; init; }

    [JsonPropertyName("fundingRate")]
    public decimal FundingRate { get; init; }

    [JsonPropertyName("fundingTime")]
    public required string FundingTime { get; init; }
}

/// <summary>OKX 标记价（用于把持仓量之外的价格口径补齐；合约名不带千倍前缀，价格即每 1 个币）。</summary>
public sealed class OkxMarkPrice
{
    [JsonPropertyName("instId")]
    public required string InstrumentId { get; init; }

    [JsonPropertyName("markPx")]
    public decimal MarkPrice { get; init; }
}
