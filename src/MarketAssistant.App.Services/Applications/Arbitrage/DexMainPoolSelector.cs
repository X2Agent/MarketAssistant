using System.Globalization;
using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>DEX 主池：流动性最大的同名交易对及其美元价格。</summary>
internal sealed record DexMainPool(DexScreenerPair Pair, decimal PriceUsd, decimal LiquidityUsd);

/// <summary>
/// 从 DexScreener 按符号搜到的交易对里挑出可与 CEX 价格比较的主池（纯计算）。
/// 按符号搜索会混入大量同名山寨币，所以必须同时满足：符号一致、流动性与成交量达标、价格与 CEX 相差不大；
/// 满足条件的再取流动性最大者。挑不出来说明没有可比较的主池，不能用最接近的凑数。
/// </summary>
internal static class DexMainPoolSelector
{
    public const decimal MinLiquidityUsd = 500_000m;

    public const decimal MinVolume24hUsd = 200_000m;

    /// <summary>与 CEX 价格相差超过该比例，视为不是同一资产（同名代币、桥接或包装变体）。</summary>
    public const decimal MaxPriceDeviationRatio = 0.2m;

    public static DexMainPool? Select(string baseSymbol, decimal cexPrice, IEnumerable<DexScreenerPair> pairs) =>
        pairs
            .Select(pair => (Pair: pair, Price: ParsePrice(pair.PriceUsd)))
            .Where(candidate =>
                string.Equals(candidate.Pair.BaseToken.Symbol, baseSymbol, StringComparison.OrdinalIgnoreCase)
                && candidate.Price is > 0
                && Math.Abs(candidate.Price.Value - cexPrice) / cexPrice <= MaxPriceDeviationRatio
                && candidate.Pair.Liquidity?.Usd >= MinLiquidityUsd
                && candidate.Pair.Volume?.H24 >= MinVolume24hUsd)
            .Select(candidate => new DexMainPool(candidate.Pair, candidate.Price!.Value, candidate.Pair.Liquidity!.Usd!.Value))
            .MaxBy(pool => pool.LiquidityUsd);

    private static decimal? ParsePrice(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var price) ? price : null;
}
