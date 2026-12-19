using System.Collections.Concurrent;
using System.Globalization;
using MarketAssistant.Applications.Charts;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Caching.Memory;
using Polly.RateLimiting;

namespace MarketAssistant.Applications.ChainTokens;

/// <summary>
/// 链上代币（DEX）行情服务：搜索、批量行情、K 线。
/// 资产身份是代币（<c>chain:address</c>），行情与 K 线来自**显式选定的一个池**——不能信 DexScreener
/// <c>tokens/v1</c> 的“主池”（实测不一定是流动性最大的），也不能取 <c>priceUsd</c> 当成代币价格而不核对 base 取向。
/// 选池（流动性最大且代币为 base 的交易对）缓存 30 分钟，过期后重新选，流动性塌陷的池会被自然换掉；
/// 请求成功但没有可用池的代币同样缓存 30 分钟。
/// </summary>
public sealed class ChainTokenMarketService(
    DexScreenerClient dexScreener,
    GeckoTerminalClient geckoTerminal,
    IMemoryCache memoryCache)
{
    public const int MaxSearchResults = 8;
    public const decimal MinSearchLiquidityUsd = 20_000m;
    public const decimal MinSearchVolume24hUsd = 5_000m;

    /// <summary>DexScreener 批量接口单次上限；超过 30 个地址会静默返回空。</summary>
    private const int PairBatchSize = 30;

    private const int PoolResolveConcurrency = 4;

    /// <summary>K 线单次请求上限（GeckoTerminal 限制）。</summary>
    private const int MaxCandlesPerRequest = 1000;

    private static readonly TimeSpan PoolPinLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuoteLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IntradayKLineLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LongKLineLifetime = TimeSpan.FromMinutes(5);

    private readonly DexScreenerClient _dexScreener = dexScreener;
    private readonly GeckoTerminalClient _geckoTerminal = geckoTerminal;
    private readonly IMemoryCache _memoryCache = memoryCache;

    private readonly record struct ResolvedPool(string PairAddress, DexScreenerPair? Fresh);

    /// <summary>
    /// 搜索链上代币：符号 / 名称查询只保留八条主流链上流动性与成交额达标的 base 取向交易对，
    /// 同一代币取流动性最大者，按流动性降序最多 <see cref="MaxSearchResults"/> 条；
    /// 粘贴合约地址不过滤流动性——用户明确要这枚币，由他自己判断。
    /// </summary>
    public async Task<List<ChainTokenQuote>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        query = query.Trim();
        var byAddress = CryptoAssetRef.IsContractAddress(query);
        var pairs = await _dexScreener.SearchPairsAsync(query, cancellationToken);

        return [.. pairs
            .Where(pair => ChainRegistry.IsSupported(pair.ChainId)
                && CryptoAssetRef.IsContractAddress(pair.BaseToken.Address)
                && ParsePrice(pair.PriceUsd) is > 0
                && (byAddress
                    ? string.Equals(pair.BaseToken.Address, query, StringComparison.OrdinalIgnoreCase)
                    : MatchesKeyword(pair.BaseToken, query)
                        && pair.Liquidity?.Usd >= MinSearchLiquidityUsd
                        && pair.Volume?.H24 >= MinSearchVolume24hUsd))
            .Select(pair => (Asset: CryptoAssetRef.Parse($"{pair.ChainId}:{pair.BaseToken.Address}"), Pair: pair))
            .GroupBy(candidate => candidate.Asset.Key)
            .Select(group => group.MaxBy(candidate => candidate.Pair.Liquidity?.Usd ?? 0m))
            .OrderByDescending(candidate => candidate.Pair.Liquidity?.Usd ?? 0m)
            .Take(MaxSearchResults)
            .Select(candidate => ToQuote(candidate.Asset, candidate.Pair)!)];
    }

    /// <summary>
    /// 批量取行情，键为 <c>chain:address</c> 规范键。结果缓存 10 秒（实时轮询与价格告警共用）；
    /// 没有可用交易对或池已消失的代币不出现在结果里，网络错误向外抛出。
    /// </summary>
    public async Task<Dictionary<string, ChainTokenQuote>> GetQuotesAsync(
        IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        var quotes = new Dictionary<string, ChainTokenQuote>();
        var misses = new List<CryptoAssetRef>();
        foreach (var asset in keys.Select(CryptoAssetRef.Parse).DistinctBy(asset => asset.Key))
        {
            if (_memoryCache.TryGetValue(QuoteCacheKey(asset), out ChainTokenQuote? cached) && cached is not null)
            {
                quotes[asset.Key] = cached;
                continue;
            }

            misses.Add(asset);
        }

        if (misses.Count == 0)
        {
            return quotes;
        }

        var pools = new ConcurrentDictionary<string, ResolvedPool>();
        await Parallel.ForEachAsync(
            misses,
            new ParallelOptions { MaxDegreeOfParallelism = PoolResolveConcurrency, CancellationToken = cancellationToken },
            async (asset, token) =>
            {
                if (await ResolvePoolAsync(asset, token) is { } pool)
                {
                    pools[asset.Key] = pool;
                }
            });

        // 刚选池时响应里已带最新行情，直接使用；其余已固定的池按链分块批量取价
        var pinned = new List<(CryptoAssetRef Asset, string PairAddress)>();
        foreach (var asset in misses)
        {
            if (!pools.TryGetValue(asset.Key, out var pool))
            {
                continue;
            }

            if (pool.Fresh is null)
            {
                pinned.Add((asset, pool.PairAddress));
            }
            else if (ToQuote(asset, pool.Fresh) is { } fresh)
            {
                quotes[asset.Key] = CacheQuote(asset, fresh);
            }
        }

        foreach (var chainGroup in pinned.GroupBy(item => item.Asset.Chain!))
        {
            foreach (var chunk in chainGroup.Chunk(PairBatchSize))
            {
                var pairs = await _dexScreener.GetPairsAsync(
                    chainGroup.Key, [.. chunk.Select(item => item.PairAddress)], cancellationToken);
                foreach (var (asset, pairAddress) in chunk)
                {
                    var pair = pairs.FirstOrDefault(candidate =>
                        string.Equals(candidate.PairAddress, pairAddress, StringComparison.OrdinalIgnoreCase));
                    if (pair is null)
                    {
                        // 池已消失：丢弃固定，下次重新选池
                        _memoryCache.Remove(PoolCacheKey(asset));
                        continue;
                    }

                    if (ToQuote(asset, pair) is { } quote)
                    {
                        quotes[asset.Key] = CacheQuote(asset, quote);
                    }
                }
            }
        }

        return quotes;
    }

    /// <summary>
    /// 取 K 线，时间升序，已填充昨收 / 涨跌额 / 涨跌幅；成交量与成交额均为美元成交额。
    /// 日线及以上缓存 5 分钟、分钟线缓存 60 秒；周线、月线由日线聚合（接口无此周期）。
    /// 没有可用交易对或池未被 GeckoTerminal 收录返回空列表；限流与网络错误抛 <see cref="FriendlyException"/>。
    /// </summary>
    public async Task<List<KLineData>> GetKLineAsync(
        string key, KLineType type, int count, CancellationToken cancellationToken = default)
    {
        var asset = CryptoAssetRef.Parse(key);
        if (await ResolvePoolAsync(asset, cancellationToken) is not { } pool)
        {
            return [];
        }

        var (timeframe, aggregate, limit) = type switch
        {
            KLineType.Minute5 => ("minute", 5, count),
            KLineType.Minute15 => ("minute", 15, count),
            KLineType.Weekly => ("day", 1, count * 7),
            KLineType.Monthly => ("day", 1, count * 31),
            _ => ("day", 1, count)
        };
        limit = Math.Min(limit, MaxCandlesPerRequest);

        var cacheKey = $"ChainTokenKLine:{asset.Key}:{type}:{limit}";
        if (_memoryCache.TryGetValue(cacheKey, out List<KLineData>? cached) && cached is not null)
        {
            return [.. cached];
        }

        List<GeckoTerminalCandle> candles;
        try
        {
            candles = await _geckoTerminal.GetOhlcvAsync(
                asset.Chain!, pool.PairAddress, asset.Address!, timeframe, aggregate, limit, cancellationToken);
        }
        catch (RateLimiterRejectedException ex)
        {
            throw new FriendlyException("链上 K 线请求过于频繁，请稍后再试", ex);
        }

        var klines = candles.Select(ToKLine).ToList();
        if (type is KLineType.Weekly or KLineType.Monthly)
        {
            klines = AggregateDaily(klines, type);
        }

        klines = [.. klines.TakeLast(count)];
        CryptoKLineService.CalculatePriceChanges(klines);

        _memoryCache.Set(cacheKey, klines, type is KLineType.Minute5 or KLineType.Minute15 ? IntradayKLineLifetime : LongKLineLifetime);
        return [.. klines];
    }

    /// <summary>
    /// 选主池：只认 base 为目标代币的交易对（否则 priceUsd 是另一枚代币的价格），取流动性最大者；没有则为 null。
    /// </summary>
    internal static DexScreenerPair? SelectMainPool(CryptoAssetRef asset, IEnumerable<DexScreenerPair> pairs)
    {
        var comparison = ChainRegistry.IsEvm(asset.Chain!) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return pairs
            .Where(pair => string.Equals(pair.BaseToken.Address, asset.Address, comparison) && ParsePrice(pair.PriceUsd) is > 0)
            .MaxBy(pair => pair.Liquidity?.Usd ?? 0m);
    }

    /// <summary>
    /// 日线聚合为周线（周一起算的自然周）或月线（自然月）：开 = 首根、高 = 最大、低 = 最小、收 = 末根、量 = 求和。
    /// 输入须按时间升序。
    /// </summary>
    internal static List<KLineData> AggregateDaily(IReadOnlyList<KLineData> daily, KLineType type) =>
    [.. daily
        .GroupBy(candle => type == KLineType.Weekly
            ? candle.Timestamp.Date.AddDays(-(((int)candle.Timestamp.DayOfWeek + 6) % 7))
            : new DateTime(candle.Timestamp.Year, candle.Timestamp.Month, 1))
        .OrderBy(group => group.Key)
        .Select(group => new KLineData
        {
            Timestamp = group.Key,
            Open = group.First().Open,
            High = group.Max(candle => candle.High),
            Low = group.Min(candle => candle.Low),
            Close = group.Last().Close,
            Volume = group.Sum(candle => candle.Volume),
            Amount = group.Sum(candle => candle.Amount)
        })];

    /// <summary>
    /// 取固定池：缓存命中直接返回地址；未命中请求交易对列表选池，并带回此刻的行情。
    /// 请求成功却没有可用池（空投垃圾币）同样缓存，免得每次刷新都重新请求；网络失败向外抛出，不缓存。
    /// </summary>
    private async Task<ResolvedPool?> ResolvePoolAsync(CryptoAssetRef asset, CancellationToken cancellationToken)
    {
        if (_memoryCache.TryGetValue(PoolCacheKey(asset), out string? pairAddress) && pairAddress is not null)
        {
            return new ResolvedPool(pairAddress, null);
        }

        if (_memoryCache.TryGetValue(NoPoolCacheKey(asset), out _))
        {
            return null;
        }

        var pairs = await _dexScreener.GetTokenPairsAsync(asset.Chain!, asset.Address!, cancellationToken);
        if (SelectMainPool(asset, pairs) is not { } pair)
        {
            _memoryCache.Set(NoPoolCacheKey(asset), true, PoolPinLifetime);
            return null;
        }

        _memoryCache.Set(PoolCacheKey(asset), pair.PairAddress, PoolPinLifetime);
        return new ResolvedPool(pair.PairAddress, pair);
    }

    private ChainTokenQuote CacheQuote(CryptoAssetRef asset, ChainTokenQuote quote)
    {
        _memoryCache.Set(QuoteCacheKey(asset), quote, QuoteLifetime);
        return quote;
    }

    private static ChainTokenQuote? ToQuote(CryptoAssetRef asset, DexScreenerPair pair)
    {
        if (ParsePrice(pair.PriceUsd) is not { } price || price <= 0)
        {
            return null;
        }

        DateTime? poolCreatedAt = pair.PairCreatedAt is { } createdAtMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(createdAtMilliseconds).UtcDateTime
            : null;
        return new ChainTokenQuote(
            asset,
            pair.BaseToken.Symbol,
            pair.BaseToken.Name,
            price,
            pair.PriceChange?.H24,
            pair.Volume?.H24,
            pair.Liquidity?.Usd ?? 0m,
            pair.Fdv,
            pair.MarketCap,
            poolCreatedAt,
            pair.DexId,
            pair.QuoteToken.Symbol,
            pair.PairAddress);
    }

    private static KLineData ToKLine(GeckoTerminalCandle candle) => new()
    {
        Timestamp = candle.Time.DateTime,
        Open = candle.Open,
        High = candle.High,
        Low = candle.Low,
        Close = candle.Close,
        Volume = candle.VolumeUsd,
        Amount = candle.VolumeUsd
    };

    private static bool MatchesKeyword(DexScreenerToken token, string keyword) =>
        token.Symbol.Contains(keyword, StringComparison.OrdinalIgnoreCase)
        || token.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    internal static decimal? ParsePrice(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var price) ? price : null;

    internal static string PoolCacheKey(CryptoAssetRef asset) => $"ChainTokenPool:{asset.Key}";

    internal static string NoPoolCacheKey(CryptoAssetRef asset) => $"ChainTokenNoPool:{asset.Key}";

    internal static string QuoteCacheKey(CryptoAssetRef asset) => $"ChainTokenQuote:{asset.Key}";
}
