using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 稳定币脱锚检测（纯计算）：以 DefiLlama 价格相对 1 美元的偏离为准，交易所报价（相对 USDT）只作为第二来源展示。
/// </summary>
public static class StablecoinDepegDetector
{
    /// <summary>只跟踪流通量不低于该值的美元稳定币：长尾稳定币的价格源稀疏，偏离多为数据噪声而不是真实脱锚。</summary>
    public const decimal MinCirculatingUsd = 500_000_000m;

    /// <param name="stablecoins">DefiLlama 稳定币列表。</param>
    /// <param name="venuePrices">交易所 SYMBOL/USDT 报价，键为稳定币符号；没有报价的稳定币不在其中。</param>
    /// <param name="thresholdPercent">偏离 1 美元达到该百分比即视为脱锚。</param>
    /// <returns>按偏离幅度从大到小排序，脱锚的排在最前。</returns>
    public static IReadOnlyList<StablecoinStatus> Evaluate(
        IEnumerable<DefiLlamaStablecoin> stablecoins,
        IReadOnlyDictionary<string, decimal> venuePrices,
        decimal thresholdPercent) =>
        [.. stablecoins
            .Where(coin => coin.PegType == "peggedUSD" && coin.Price is > 0 && coin.Circulating?.PeggedUsd >= MinCirculatingUsd)
            .Select(coin =>
            {
                var deviationPercent = (coin.Price!.Value - 1m) * 100m;
                return new StablecoinStatus(
                    coin.Symbol,
                    coin.Name,
                    coin.Price.Value,
                    deviationPercent,
                    Math.Abs(deviationPercent) >= thresholdPercent,
                    venuePrices.TryGetValue(coin.Symbol, out var venuePrice) ? venuePrice : null,
                    coin.Circulating!.PeggedUsd!.Value);
            })
            .OrderByDescending(status => Math.Abs(status.DeviationPercent))];
}
