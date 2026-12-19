using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.DataProviders;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// Binance USDⓈ-M 永续：合约名 BASEUSDT，千倍合约为 1000BASEUSDT（标记价折算回每 1 个币）。
/// 没有公开的批量持仓量接口（<c>premiumIndex</c> 不带 symbol 也不给持仓量），因此不参与候选池，只在逐币比较时作为场所加入。
/// </summary>
public sealed class BinanceDerivativesSource(BinanceMarketDataService binanceService) : IVenueDerivativesSource
{
    public string Venue => DerivativesVenues.Binance;

    public string SourceName => "Binance 合约";

    public bool SupportsBatchOpenInterest => false;

    public async Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken)
    {
        foreach (var (contract, multiplier) in new[] { ($"{baseAsset}USDT", 1m), ($"1000{baseAsset}USDT", 1000m) })
        {
            BinancePremiumIndexResponse? premium;
            try
            {
                premium = await binanceService.GetPremiumIndexAsync(contract, cancellationToken);
            }
            catch (BinanceInvalidSymbolException)
            {
                continue;
            }

            if (premium is null)
                continue;

            var history = binanceService.GetFundingRateHistoryAsync(contract, limit: 1, cancellationToken: cancellationToken);
            var openInterest = binanceService.GetOpenInterestHistAsync(contract, "5m", 1, cancellationToken);
            var listedIntervals = binanceService.GetFundingIntervalHoursAsync(cancellationToken);
            await Task.WhenAll(history, openInterest, listedIntervals);

            // Binance 的结算周期随合约且会被调整：fundingInfo 列出的合约以它为准（权威，不受结算时刻前后的取数时序影响）；
            // 没有列出的合约退回“下次结算时间 - 最近一次已结算时间”取整到小时——它在结算时刻前后，
            // 最近一次记录若还没写入会算成 2 倍周期，所以只作为兜底
            var lastSettlement = (await history).LastOrDefault();
            int? intervalHours = (await listedIntervals).TryGetValue(contract, out var listedHours)
                ? listedHours
                : lastSettlement is null
                    ? null
                    : (int)Math.Round((double)(premium.NextFundingTime - lastSettlement.FundingTime) / VenueQuoteBuilder.MillisecondsPerHour);

            return VenueQuoteBuilder.Build(
                Venue,
                contract,
                premium.LastFundingRate,
                intervalHours,
                premium.NextFundingTime > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(premium.NextFundingTime) : null,
                premium.MarkPrice / multiplier,
                (await openInterest).LastOrDefault()?.SumOpenInterestValue);
        }

        return null;
    }

    public Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("Binance 没有公开的批量持仓量接口");

    public async Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var records = await binanceService.GetFundingRateHistoryAsync(
            contract, limit: 1000, startTime: start.ToUnixTimeMilliseconds(), endTime: end.ToUnixTimeMilliseconds(), cancellationToken: cancellationToken);

        return [.. records.Select(record => new SettledFunding(DateTimeOffset.FromUnixTimeMilliseconds(record.FundingTime), record.FundingRate))];
    }
}
