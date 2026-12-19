using System.Globalization;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.DataProviders.Derivatives;
using Microsoft.Extensions.Caching.Memory;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// OKX 永续：合约名 <c>{BASE}-USDT-SWAP</c>，**没有千倍前缀**（PEPE 就是 PEPE-USDT-SWAP，面值差异体现在规格的 ctVal 上），
/// 标记价已经是每 1 个币的价格。标记价与持仓量都能一次取全市场，按 30 秒缓存后共用，
/// 避免雷达一轮几十个币都拉一次全表。
/// </summary>
public sealed class OkxDerivativesSource(OkxClient okxClient, IMemoryCache memoryCache) : IVenueDerivativesSource
{
    public string Venue => DerivativesVenues.Okx;

    public string SourceName => "OKX";

    public bool SupportsBatchOpenInterest => true;

    public async Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken)
    {
        var contract = $"{baseAsset.ToUpperInvariant()}-USDT-SWAP";
        var funding = await okxClient.GetFundingRateAsync(contract, cancellationToken);
        if (funding is null)
            return null;

        // 结算周期 = 下次结算时刻 − 本次结算时刻；任一缺失则周期与年化都为 null（不假设 8 小时）
        int? intervalHours = null;
        DateTimeOffset? nextFundingTime = null;
        if (long.TryParse(funding.FundingTime, CultureInfo.InvariantCulture, out var currentMilliseconds)
            && long.TryParse(funding.NextFundingTime, CultureInfo.InvariantCulture, out var nextMilliseconds)
            && nextMilliseconds > currentMilliseconds)
        {
            intervalHours = (int)Math.Round((double)(nextMilliseconds - currentMilliseconds) / VenueQuoteBuilder.MillisecondsPerHour);
            nextFundingTime = DateTimeOffset.FromUnixTimeMilliseconds(nextMilliseconds);
        }

        var snapshot = await GetSnapshotAsync(cancellationToken);
        return VenueQuoteBuilder.Build(
            Venue,
            contract,
            funding.FundingRate,
            intervalHours,
            nextFundingTime,
            // 批量表里没有该合约时为 null（不让价格与持仓静默变成 0）
            snapshot.MarkPrices.TryGetValue(contract, out var markPrice) ? markPrice : null,
            snapshot.OpenInterest.TryGetValue(contract, out var openInterest) ? openInterest : null);
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken)
    {
        var openInterest = await okxClient.GetOpenInterestAsync(cancellationToken);
        return openInterest
            .Where(item => item.OpenInterestUsd > 0)
            .GroupBy(item => DerivativeContractNames.ToBaseSymbol(item.InstrumentId), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key is not null)
            .ToDictionary(group => group.Key!, group => group.Max(item => item.OpenInterestUsd), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// OKX 的历史接口只支持从最新往回取（单页 100 条），客户端翻页到覆盖窗口起点为止，终点之后的记录在本地剔除。
    /// 起点早于 OKX 的历史保留期时取不到最早的结算，由 <see cref="Arbitrage.RadarRecordStatistics"/> 识别为数据不全。
    /// </summary>
    public async Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var startMilliseconds = start.ToUnixTimeMilliseconds();
        var endMilliseconds = end.ToUnixTimeMilliseconds();
        var records = await okxClient.GetFundingHistorySinceAsync(contract, start, cancellationToken);
        return
        [
            .. records
                .Select(record => new SettledFunding(
                    DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(record.FundingTime, CultureInfo.InvariantCulture)), record.FundingRate))
                .Where(record => record.SettledAt.ToUnixTimeMilliseconds() >= startMilliseconds
                                 && record.SettledAt.ToUnixTimeMilliseconds() <= endMilliseconds)
        ];
    }

    private Task<(Dictionary<string, decimal> MarkPrices, Dictionary<string, decimal> OpenInterest)> GetSnapshotAsync(
        CancellationToken cancellationToken) =>
        memoryCache.GetOrCreateAsync("Okx:perpSnapshot", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);

            var pricesTask = okxClient.GetMarkPricesAsync(cancellationToken);
            var openInterestTask = okxClient.GetOpenInterestAsync(cancellationToken);
            await Task.WhenAll(pricesTask, openInterestTask);

            return (
                (await pricesTask)
                    .GroupBy(item => item.InstrumentId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().MarkPrice, StringComparer.Ordinal),
                (await openInterestTask)
                    .GroupBy(item => item.InstrumentId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().OpenInterestUsd, StringComparer.Ordinal));
        })!;
}
