using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.DataProviders.Derivatives;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// Hyperliquid 永续：合约名 BASE，千倍合约为 kBASE（标记价折算回每 1 个币）。每小时结算一次，下次结算在下一个整点。
/// 整表一次取全市场，参与候选池。
/// </summary>
public sealed class HyperliquidDerivativesSource(HyperliquidClient hyperliquidClient) : IVenueDerivativesSource
{
    public string Venue => DerivativesVenues.Hyperliquid;

    public string SourceName => "Hyperliquid";

    public bool SupportsBatchOpenInterest => true;

    public async Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken)
    {
        foreach (var (contract, multiplier) in new[] { (baseAsset, 1m), ($"k{baseAsset}", 1000m) })
        {
            var perp = await hyperliquidClient.GetPerpAsync(contract, cancellationToken);
            if (perp is null)
                continue;

            var now = DateTimeOffset.UtcNow;
            var nextHour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(1);

            // Hyperliquid 每小时结算一次，资金费率字段就是一小时的费率
            return VenueQuoteBuilder.Build(Venue, contract, perp.HourlyFundingRate, 1, nextHour, perp.MarkPrice / multiplier, perp.OpenInterestUsd);
        }

        return null;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken) =>
        await hyperliquidClient.GetOpenInterestBySymbolAsync(cancellationToken);

    /// <summary>Hyperliquid 的历史接口只有起点，终点之后的记录在本地剔除。</summary>
    public async Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var endMilliseconds = end.ToUnixTimeMilliseconds();
        var records = await hyperliquidClient.GetFundingHistoryAsync(contract, start, cancellationToken);
        return
        [
            .. records
                .Where(record => record.Time <= endMilliseconds)
                .Select(record => new SettledFunding(DateTimeOffset.FromUnixTimeMilliseconds(record.Time), record.FundingRate))
        ];
    }
}
