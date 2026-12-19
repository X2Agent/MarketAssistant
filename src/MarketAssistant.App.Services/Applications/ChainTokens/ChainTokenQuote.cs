using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.ChainTokens;

/// <summary>
/// 链上代币在选定主池上的一次行情快照。价格是代币本身的美元价（不是池内另一侧代币的价格），
/// 成交额、流动性均为美元；DexScreener 缺失的字段为 null。
/// </summary>
public sealed record ChainTokenQuote(
    CryptoAssetRef Asset,
    string Symbol,
    string Name,
    decimal PriceUsd,
    decimal? ChangePercent24h,
    decimal? Volume24hUsd,
    decimal LiquidityUsd,
    decimal? Fdv,
    decimal? MarketCap,
    DateTime? PoolCreatedAtUtc,
    string DexId,
    string QuoteSymbol,
    string PairAddress)
{
    /// <summary>形如 <c>PEPE · Ethereum</c> 的展示名，区分跨链同名代币。</summary>
    public string DisplayName => $"{Symbol} · {ChainRegistry.ToDisplayName(Asset.Chain!)}";
}
