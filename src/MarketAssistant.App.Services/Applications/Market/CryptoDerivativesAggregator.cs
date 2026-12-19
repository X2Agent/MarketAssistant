using MarketAssistant.Agents.Tools.Models.Crypto;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// 跨场所永续合约汇总：同一币种在所有已注册场所（<see cref="IVenueDerivativesSource"/>）的当期资金费率（统一年化口径）与持仓量。
/// 场所之间互相隔离——某个场所没有该合约或请求失败只标注状态，不影响其余场所。
/// 新增场所不改本类：实现 <see cref="IVenueDerivativesSource"/> 并注册即可。
/// </summary>
public sealed class CryptoDerivativesAggregator(
    IEnumerable<IVenueDerivativesSource> venueSources,
    IMemoryCache memoryCache,
    ILogger<CryptoDerivativesAggregator> logger) : ISettledFundingSource
{
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(7);

    // 已结算的历史每个结算周期才增加一条，半小时的缓存不会让统计明显滞后
    private static readonly TimeSpan HistoryCacheDuration = TimeSpan.FromMinutes(30);

    /// <summary>已注册的场所来源，按注册顺序；雷达据此生成数据来源状态与失败归属。</summary>
    public IReadOnlyList<IVenueDerivativesSource> Sources { get; } = [.. venueSources];

    /// <param name="symbol">币种代码，BTC、BTCUSDT、BTC/USDT 均可</param>
    public async Task<CrossVenueDerivatives> GetAsync(string symbol, CancellationToken cancellationToken = default)
    {
        var baseAsset = CryptoSymbolConverter.ExtractBaseCurrency(CryptoSymbolConverter.ToBinanceFormat(symbol));

        var venues = await Task.WhenAll(Sources.Select(source =>
            QueryVenueAsync(source.Venue, baseAsset, () => source.GetPerpetualAsync(baseAsset, cancellationToken))));

        var ranked = venues
            .Where(venue => venue.AnnualizedFundingPercent is not null)
            .OrderBy(venue => venue.AnnualizedFundingPercent)
            .ToList();
        var comparable = ranked.Count >= 2;

        return new CrossVenueDerivatives
        {
            Symbol = baseAsset,
            Venues = [.. venues],
            HighestFundingVenue = comparable ? ranked[^1].Venue : null,
            LowestFundingVenue = comparable ? ranked[0].Venue : null,
            AnnualizedFundingSpreadPercent = comparable ? ranked[^1].AnnualizedFundingPercent - ranked[0].AnnualizedFundingPercent : null,
            TotalOpenInterestUsd = venues.Sum(venue => venue.OpenInterestUsd ?? 0m)
        };
    }

    /// <summary>
    /// 近 7 天已结算的资金费率汇总（累计、次数、为负次数）。quote 必须来自 <see cref="GetAsync"/> 中状态为 Available 的场所；
    /// 故障向外抛出，由调用方决定是否忽略历史统计。按场所与合约缓存。
    /// </summary>
    public async Task<FundingHistorySummary> GetFundingHistoryAsync(VenueDerivativesQuote quote, CancellationToken cancellationToken = default)
    {
        var contract = quote.Contract!;

        return (await memoryCache.GetOrCreateAsync($"FundingHistory:{quote.Venue}:{contract}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = HistoryCacheDuration;

            var end = DateTimeOffset.UtcNow;
            var settled = await GetSettledFundingAsync(quote.Venue, contract, end - HistoryWindow, end, cancellationToken);
            return new FundingHistorySummary(
                Math.Round(settled.Sum(record => record.Rate) * 100, 6), settled.Count, settled.Count(record => record.Rate < 0));
        }))!;
    }

    /// <summary>
    /// 读取合约在 [start, end] 内已结算的资金费率（含结算时间）。故障向外抛出且不缓存，不与“窗口内没有结算”混淆。
    /// </summary>
    public async Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string venue, string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
    {
        var source = Sources.FirstOrDefault(item => item.Venue == venue)
            ?? throw new ArgumentOutOfRangeException(nameof(venue), venue, "未知场所");

        return await source.GetSettledFundingAsync(contract, start, end, cancellationToken);
    }

    /// <summary>
    /// 各场所在列永续的持仓量名义值（USD），按**基础币种符号**归一，供候选池构建一次取全市场。
    /// </summary>
    /// <remarks>
    /// 只用能批量取到的场所（<see cref="IVenueDerivativesSource.SupportsBatchOpenInterest"/>）；
    /// 其余场所不参与建池，但仍会在逐个币种比较时作为场所加入。
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>>> GetVenueOpenInterestAsync(
        CancellationToken cancellationToken = default)
    {
        var batchSources = Sources.Where(source => source.SupportsBatchOpenInterest).ToList();
        var tables = await Task.WhenAll(batchSources.Select(source => QueryOpenInterestAsync(source, cancellationToken)));

        var venues = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        foreach (var (source, table) in batchSources.Zip(tables))
        {
            if (table is not null)
                venues[source.Venue] = table;
        }

        return venues;
    }

    /// <summary>
    /// 单个场所的隔离边界：没有合约记为 NotListed，故障记为 Failed 并带原因，取消照常向上传播。
    /// </summary>
    private async Task<VenueDerivativesQuote> QueryVenueAsync(string venue, string baseAsset, Func<Task<VenueDerivativesQuote?>> query)
    {
        try
        {
            return await query() ?? new VenueDerivativesQuote { Venue = venue, Status = VenueDataStatus.NotListed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Venue} 永续合约数据获取失败: {BaseAsset}", venue, baseAsset);
            // 取首行：币安地区受限的提示带多行建议文案，工具结果只需要原因
            return new VenueDerivativesQuote
            {
                Venue = venue,
                Status = VenueDataStatus.Failed,
                Error = ex.Message.Split('\n')[0]
            };
        }
    }

    /// <summary>批量取数的隔离边界：失败只让该场所不参与建池，取消照常向上传播。</summary>
    private async Task<IReadOnlyDictionary<string, decimal>?> QueryOpenInterestAsync(IVenueDerivativesSource source, CancellationToken cancellationToken)
    {
        try
        {
            return await source.GetOpenInterestByBaseSymbolAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Venue} 的 openInterest 取数失败，该场所不参与候选池", source.Venue);
            return null;
        }
    }
}
