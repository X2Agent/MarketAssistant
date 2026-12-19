using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>
/// 统一估值：币安币种与各链原生币取币安现货 <c>XXXUSDT</c> 最新价，链上代币取 DEX 选定主池的价格，一律按美元计价（USDT 按 1 美元计）。
/// 两类价格源各自批量请求、互相隔离：某一类失败只让它自己的持仓显示“未估值”并写明原因，不拖垮整页。
/// </summary>
public sealed class PortfolioValuer(
    BinanceMarketDataService binanceMarketData,
    ChainTokenMarketService chainTokenMarket,
    ILogger<PortfolioValuer> logger)
{
    /// <summary>主池流动性低于此值的链上代币不估值，防止空投垃圾币以假流动性虚增净值。</summary>
    public const decimal MinChainTokenLiquidityUsd = 10_000m;

    private const string Tether = "USDT";

    private readonly record struct Loaded<TData>(TData Data, string? Error);

    internal async Task<List<PortfolioHolding>> ValueAsync(IReadOnlyList<RawPosition> positions, CancellationToken cancellationToken = default)
    {
        var chainKeys = positions.Where(position => CryptoAssetRef.IsChainToken(position.AssetKey))
            .Select(position => position.AssetKey).Distinct().ToList();

        var cexTask = LoadIsolatedAsync("币安行情", positions.Any(IsCexCoinNeedingPrice), () => LoadBinancePricesAsync(cancellationToken));
        var chainTask = LoadIsolatedAsync("链上代币行情", chainKeys.Count > 0, () => chainTokenMarket.GetQuotesAsync(chainKeys, cancellationToken));
        await Task.WhenAll(cexTask, chainTask);

        return [.. positions.Select(position => ToHolding(position, cexTask.Result, chainTask.Result))];
    }

    private static bool IsCexCoinNeedingPrice(RawPosition position) =>
        position.MarketType == MarketType.Crypto
        && !CryptoAssetRef.IsChainToken(position.AssetKey)
        && position.AssetKey != Tether;

    /// <summary>价格源整体失败时记录并转成该类持仓的未估值原因；没有需要查价的持仓时不发请求。</summary>
    private async Task<Loaded<TData>> LoadIsolatedAsync<TData>(string sourceName, bool needed, Func<Task<TData>> load)
        where TData : new()
    {
        if (!needed)
        {
            return new Loaded<TData>(new TData(), null);
        }

        try
        {
            return new Loaded<TData>(await load(), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "资产总览获取{Source}失败", sourceName);
            return new Loaded<TData>(new TData(), $"{sourceName}获取失败：{ex.Message}");
        }
    }

    private async Task<Dictionary<string, decimal>> LoadBinancePricesAsync(CancellationToken cancellationToken)
    {
        var tickers = await binanceMarketData.GetAll24hrTickersAsync(cancellationToken);
        return tickers.ToDictionary(ticker => ticker.Symbol.ToUpperInvariant(), ticker => ticker.LastPrice);
    }

    private static PortfolioHolding ToHolding(
        RawPosition position,
        Loaded<Dictionary<string, decimal>> binancePrices,
        Loaded<Dictionary<string, ChainTokenQuote>> chainQuotes) =>
        CryptoAssetRef.IsChainToken(position.AssetKey)
            ? ValueChainToken(position, chainQuotes)
            : ValueCexCoin(position, binancePrices);

    private static PortfolioHolding ValueChainToken(RawPosition position, Loaded<Dictionary<string, ChainTokenQuote>> loaded)
    {
        if (!loaded.Data.TryGetValue(position.AssetKey, out var quote))
        {
            return Unvalued(
                position,
                CryptoAssetRef.ToDisplayCode(position.AssetKey),
                loaded.Error ?? "没有可用的 DEX 交易对（可能是空投垃圾币，或流动性已撤出）");
        }

        return quote.LiquidityUsd < MinChainTokenLiquidityUsd
            ? Unvalued(
                position,
                quote.Symbol,
                $"主池流动性仅 {quote.LiquidityUsd:N0} 美元，低于 {MinChainTokenLiquidityUsd:N0} 美元不估值（防止垃圾币虚增净值）")
            : Valued(position, quote.Symbol, quote.PriceUsd);
    }

    private static PortfolioHolding ValueCexCoin(RawPosition position, Loaded<Dictionary<string, decimal>> loaded)
    {
        var code = position.AssetKey;
        if (code == Tether)
        {
            return Valued(position, code, 1m);
        }

        return loaded.Data.TryGetValue(code + Tether, out var price) && price > 0
            ? Valued(position, code, price)
            : Unvalued(position, code, loaded.Error ?? "币安没有该币种的 USDT 交易对");
    }

    private static PortfolioHolding Valued(RawPosition position, string name, decimal price) =>
        new(position.SourceKind, position.SourceName, position.MarketType, position.AssetKey, name,
            position.Quantity, price, null);

    private static PortfolioHolding Unvalued(RawPosition position, string name, string reason) =>
        new(position.SourceKind, position.SourceName, position.MarketType, position.AssetKey, name,
            position.Quantity, null, reason);
}
