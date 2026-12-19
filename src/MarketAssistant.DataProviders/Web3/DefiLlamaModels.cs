using System.Text.Json.Serialization;

namespace MarketAssistant.DataProviders.Web3;

// DefiLlama 响应模型（仅服务数据提供者内部反序列化）：DTO 只声明被读取的字段，
// 字段口径与易错点见本层 AGENTS.md「衍生品与链上基本面实测记录」。

/// <summary>协议/链的汇总维度：手续费、协议收入、DEX 成交量。</summary>
public enum DefiLlamaMetric
{
    Fees,
    Revenue,
    DexVolume
}

/// <summary>/protocols 目录中的单个协议。子版本（如 Uniswap V3）通过 parentProtocol 归入同一父协议。</summary>
public sealed class DefiLlamaProtocol
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>协议 slug，/tvl 与 /summary 端点只认目录里出现过的值。</summary>
    [JsonPropertyName("slug")]
    public string Slug { get; set; } = string.Empty;

    [JsonPropertyName("symbol")]
    public string? Symbol { get; set; }

    [JsonPropertyName("category")]
    public string? Category { get; set; }

    [JsonPropertyName("tvl")]
    public decimal? Tvl { get; set; }

    /// <summary>TVL 日变化百分比；协议 TVL 归零时为 -100。</summary>
    [JsonPropertyName("change_1d")]
    public decimal? Change1d { get; set; }

    [JsonPropertyName("change_7d")]
    public decimal? Change7d { get; set; }

    /// <summary>市值（USD），多数协议为 null，不能当作 0。</summary>
    [JsonPropertyName("mcap")]
    public decimal? Mcap { get; set; }

    [JsonPropertyName("gecko_id")]
    public string? GeckoId { get; set; }

    /// <summary>形如 "parent#uniswap"，/summary 端点的父协议 slug 是去掉 "parent#" 后的部分。</summary>
    [JsonPropertyName("parentProtocol")]
    public string? ParentProtocol { get; set; }

    [JsonPropertyName("chains")]
    public List<string> Chains { get; set; } = [];
}

/// <summary>/v2/chains 中的单条链。</summary>
public sealed class DefiLlamaChain
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("tokenSymbol")]
    public string? TokenSymbol { get; set; }

    [JsonPropertyName("tvl")]
    public decimal? Tvl { get; set; }
}

/// <summary>/summary/{fees|dexs}/{slug} 与 /overview/{fees|dexs}/{chain} 共用的汇总字段（USD）。</summary>
public sealed class DefiLlamaSummary
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("total24h")]
    public decimal? Total24h { get; set; }

    [JsonPropertyName("total7d")]
    public decimal? Total7d { get; set; }

    [JsonPropertyName("total30d")]
    public decimal? Total30d { get; set; }

    [JsonPropertyName("change_1d")]
    public decimal? Change1d { get; set; }
}

public sealed class DefiLlamaStablecoinResponse
{
    [JsonPropertyName("peggedAssets")]
    public List<DefiLlamaStablecoin> PeggedAssets { get; set; } = [];
}

/// <summary>稳定币条目。价格为 DefiLlama 价格源，约一半的稳定币没有价格（null）。</summary>
public sealed class DefiLlamaStablecoin
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>锚定资产，美元稳定币为 "peggedUSD"，其余（peggedEUR 等）的流通量不在 peggedUSD 字段。</summary>
    [JsonPropertyName("pegType")]
    public string PegType { get; set; } = string.Empty;

    [JsonPropertyName("pegMechanism")]
    public string? PegMechanism { get; set; }

    [JsonPropertyName("price")]
    public decimal? Price { get; set; }

    [JsonPropertyName("circulating")]
    public DefiLlamaPeggedAmount? Circulating { get; set; }

    [JsonPropertyName("circulatingPrevDay")]
    public DefiLlamaPeggedAmount? CirculatingPrevDay { get; set; }

    [JsonPropertyName("circulatingPrevWeek")]
    public DefiLlamaPeggedAmount? CirculatingPrevWeek { get; set; }

    [JsonPropertyName("circulatingPrevMonth")]
    public DefiLlamaPeggedAmount? CirculatingPrevMonth { get; set; }
}

public sealed class DefiLlamaPeggedAmount
{
    [JsonPropertyName("peggedUSD")]
    public decimal? PeggedUsd { get; set; }
}
