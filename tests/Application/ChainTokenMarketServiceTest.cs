using System.Net;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 链上代币行情服务的单元测试：DexScreener / GeckoTerminal 共用一个按路径路由的 HTTP 桩，夹具取自 2026-11-29 实测响应的字段形态。
/// 核心验收：行情与 K 线来自显式选定的 base 取向主池；搜索只放行达标的主流链代币；“无数据”与“失败”可区分。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ChainTokenMarketServiceTest
{
    private static readonly CryptoAssetRef Pepe = CryptoAssetRef.Parse($"ethereum:{PepeAddress}");

    private sealed class World
    {
        public World(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            Handler = new StubHttpHandler(responder);
            var factory = Handler.CreateFactory(name => name == "GeckoTerminal"
                ? new Uri("https://api.geckoterminal.com/api/v2/")
                : new Uri("https://api.dexscreener.com/"));
            Cache = new MemoryCache(new MemoryCacheOptions());
            Service = new ChainTokenMarketService(
                new DexScreenerClient(factory, NullLogger<DexScreenerClient>.Instance),
                new GeckoTerminalClient(factory, NullLogger<GeckoTerminalClient>.Instance),
                Cache);
        }

        public StubHttpHandler Handler { get; }

        public MemoryCache Cache { get; }

        public ChainTokenMarketService Service { get; }

        public int RequestsContaining(string fragment) => Handler.RequestUrls.Count(url => url.Contains(fragment, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SearchAsync_Keyword_KeepsQualifiedBaseOrientedMainstreamPairsAndPicksDeepestPoolPerToken()
    {
        var world = new World(_ => StubHttpHandler.Json(PairsEnvelope(
            PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m),
            PairJson("ethereum", "0xsmallerpool", PepeAddress, "PEPE", "USDT", "0.000003400", 800_000m),
            PairJson("bsc", "0xbscpool", "0x25d887ce7a35172c62febfd67a1856f20faebb00", "PEPE", "WBNB", "0.000003300", 300_000m),
            PairJson("solana", "SolPool1", "5z3EqYQo9HiCEs3R84RCDMu2n7anpDMxRhdK8PSWmrRC", "PEPE", "SOL", "0.0000033", 60_000m, 20_000m),
            PairJson("ethereum", "0xpepe2pool", "0x1111111111111111111111111111111111111111", "PEPE2", "WETH", "0.01", 15_000m),
            PairJson("ethereum", "0xlowvolume", "0x2222222222222222222222222222222222222222", "BABYPEPE", "WETH", "0.01", 100_000m, 1_000m),
            PairJson("pulsechain", "0xpulse", "0x3333333333333333333333333333333333333333", "PEPE", "PLS", "0.01", 9_000_000m),
            PairJson("ethereum", "0xquoteoriented", WethAddress, "WETH", "PEPE", "3500", 50_000_000m))));

        var results = await world.Service.SearchAsync("PEPE");

        CollectionAssert.AreEqual(
            new[] { $"ethereum:{PepeAddress}", "bsc:0x25d887ce7a35172c62febfd67a1856f20faebb00", "solana:5z3EqYQo9HiCEs3R84RCDMu2n7anpDMxRhdK8PSWmrRC" },
            results.Select(result => result.Asset.Key).ToArray());
        Assert.AreEqual(PepePool, results[0].PairAddress);
        Assert.AreEqual(0.000003413m, results[0].PriceUsd);
        Assert.AreEqual("PEPE · Ethereum", results[0].DisplayName);
        Assert.AreEqual("PEPE · BNB Chain", results[1].DisplayName);
    }

    [TestMethod]
    public async Task SearchAsync_ContractAddress_SkipsLiquidityFilterAndMatchesBaseTokenOnly()
    {
        const string thinToken = "0xabcdefabcdefabcdefabcdefabcdefabcdefabcd";
        var world = new World(_ => StubHttpHandler.Json(PairsEnvelope(
            PairJson("ethereum", "0xthin", thinToken, "THIN", "WETH", "0.5", 1_200m, 10m),
            PairJson("ethereum", "0xotherbase", WethAddress, "WETH", "THIN", "3500", 9_000_000m))));

        // 用户粘贴的地址可能是大小写混排的校验和写法
        var results = await world.Service.SearchAsync("0xABCDEFabcdefABCDEFabcdefABCDEFabcdefABCD");

        var result = results.Single();
        Assert.AreEqual($"ethereum:{thinToken}", result.Asset.Key);
        Assert.AreEqual(1_200m, result.LiquidityUsd);
    }

    [TestMethod]
    public async Task SearchAsync_SolanaMint_IsPreservedWithCase()
    {
        var world = new World(_ => StubHttpHandler.Json(PairsEnvelope(
            PairJson("solana", "SolPool1", BonkMint, "BONK", "SOL", "0.0000172", 3_000_000m))));

        var result = (await world.Service.SearchAsync(BonkMint)).Single();

        Assert.AreEqual($"solana:{BonkMint}", result.Asset.Key);
    }

    [TestMethod]
    public async Task SearchAsync_MoreThanEightTokens_ReturnsTopEightByLiquidity()
    {
        var pairs = Enumerable.Range(1, 12)
            .Select(index => PairJson("ethereum", $"0xpool{index}", $"0x{index:x40}", $"DOGE{index}", "WETH", "1", 100_000m + index * 10_000m))
            .ToArray();
        var world = new World(_ => StubHttpHandler.Json(PairsEnvelope(pairs)));

        var results = await world.Service.SearchAsync("DOGE");

        Assert.HasCount(ChainTokenMarketService.MaxSearchResults, results);
        Assert.AreEqual("DOGE12", results[0].Symbol);
        Assert.AreEqual("DOGE5", results[^1].Symbol);
    }

    [TestMethod]
    public void SelectMainPool_OnlyBaseOrientedPairsAndDeepestWins()
    {
        var pairs = new[]
        {
            Deserialize(PairJson("ethereum", "0xquote", WethAddress, "WETH", "PEPE", "3500", 90_000_000m)),
            Deserialize(PairJson("ethereum", "0xsmall", PepeAddress, "PEPE", "USDT", "0.0000034", 100_000m)),
            Deserialize(PairJson("ethereum", PepePool, PepeAddress.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal), "PEPE", "WETH", "0.0000034", 5_000_000m)),
        };

        var pool = ChainTokenMarketService.SelectMainPool(Pepe, pairs);

        Assert.AreEqual(PepePool, pool!.PairAddress);
    }

    [TestMethod]
    public void SelectMainPool_SolanaMintComparisonIsCaseSensitive()
    {
        var bonk = CryptoAssetRef.Parse($"solana:{BonkMint}");
        var differentCaseOnly = Deserialize(PairJson("solana", "SolPool1", BonkMint.ToLowerInvariant(), "FAKE", "SOL", "1", 9_000_000m));

        Assert.IsNull(ChainTokenMarketService.SelectMainPool(bonk, [differentCaseOnly]));
    }

    [TestMethod]
    public void SelectMainPool_NoBaseOrientedPair_ReturnsNull()
    {
        var quoteOnly = Deserialize(PairJson("ethereum", "0xquote", WethAddress, "WETH", "PEPE", "3500", 9_000_000m));

        Assert.IsNull(ChainTokenMarketService.SelectMainPool(Pepe, [quoteOnly]));
    }

    [TestMethod]
    public async Task GetQuotesAsync_FirstCall_PinsPoolFromTokenPairsAndSecondCallHitsCache()
    {
        var world = new World(request => request.RequestUri!.AbsolutePath.StartsWith("/token-pairs/v1/ethereum/", StringComparison.Ordinal)
            ? StubHttpHandler.Json($"[{PairJson("ethereum", "0xquote", WethAddress, "WETH", "PEPE", "3500", 90_000_000m)},"
                + $"{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)}]")
            : throw new InvalidOperationException("首次取价只应请求交易对列表"));

        var first = await world.Service.GetQuotesAsync([$"ETHEREUM:{PepeAddress.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal)}"]);
        var second = await world.Service.GetQuotesAsync([Pepe.Key]);

        var quote = first[Pepe.Key];
        Assert.AreEqual(0.000003413m, quote.PriceUsd);
        Assert.AreEqual(PepePool, quote.PairAddress);
        Assert.AreEqual(5.5m, quote.ChangePercent24h);
        Assert.AreEqual(5_000_000m, quote.LiquidityUsd);
        Assert.AreSame(quote, second[Pepe.Key]);
        Assert.HasCount(1, world.Handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetQuotesAsync_QuoteCacheExpired_ReusesPinnedPoolWithBatchRequest()
    {
        var round = 0;
        var world = new World(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/token-pairs/", StringComparison.Ordinal))
            {
                return StubHttpHandler.Json($"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)}]");
            }

            Assert.AreEqual($"/latest/dex/pairs/ethereum/{PepePool}", path);
            round++;
            return StubHttpHandler.Json(PairsEnvelope(PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000004000", 5_100_000m)));
        });

        await world.Service.GetQuotesAsync([Pepe.Key]);
        world.Cache.Remove(ChainTokenMarketService.QuoteCacheKey(Pepe));
        var refreshed = (await world.Service.GetQuotesAsync([Pepe.Key]))[Pepe.Key];

        Assert.AreEqual(1, round);
        Assert.AreEqual(1, world.RequestsContaining("/token-pairs/"));
        Assert.AreEqual(0.000004m, refreshed.PriceUsd);
    }

    [TestMethod]
    public async Task GetQuotesAsync_MoreThanThirtyPinnedPools_AreBatchedInChunksOfThirty()
    {
        var world = new World(request =>
        {
            var requested = request.RequestUri!.AbsolutePath.Split('/').Last().Split(',');
            return StubHttpHandler.Json(PairsEnvelope([.. requested.Select(pool =>
                PairJson("ethereum", pool, $"0x{int.Parse(pool["0xpool".Length..]):x40}", "T", "WETH", "1", 100_000m))]));
        });
        var assets = new List<CryptoAssetRef>();
        foreach (var index in Enumerable.Range(1, 35))
        {
            var asset = CryptoAssetRef.Parse($"ethereum:0x{index:x40}");
            assets.Add(asset);
            world.Cache.Set(ChainTokenMarketService.PoolCacheKey(asset), $"0xpool{index}");
        }

        var quotes = await world.Service.GetQuotesAsync(assets.Select(asset => asset.Key));

        Assert.HasCount(35, quotes);
        Assert.AreEqual(2, world.Handler.RequestUrls.Count);
        var batchSizes = world.Handler.RequestUrls.Select(url => url.Split('/').Last().Split(',').Length).OrderDescending().ToArray();
        CollectionAssert.AreEqual(new[] { 30, 5 }, batchSizes);
    }

    [TestMethod]
    public async Task GetQuotesAsync_PinnedPoolGone_EvictsPinAndOmitsToken()
    {
        var world = new World(_ => StubHttpHandler.Json("""{"schemaVersion":"1.0.0","pairs":null}"""));
        world.Cache.Set(ChainTokenMarketService.PoolCacheKey(Pepe), PepePool);

        var quotes = await world.Service.GetQuotesAsync([Pepe.Key]);

        Assert.IsEmpty(quotes);
        Assert.IsFalse(world.Cache.TryGetValue(ChainTokenMarketService.PoolCacheKey(Pepe), out _));
    }

    [TestMethod]
    public async Task GetQuotesAsync_TokenOnlyListedAsQuote_IsOmittedWithoutError()
    {
        var world = new World(_ => StubHttpHandler.Json(
            $"[{PairJson("ethereum", "0xquote", WethAddress, "WETH", "PEPE", "3500", 90_000_000m)}]"));

        var quotes = await world.Service.GetQuotesAsync([Pepe.Key]);

        Assert.IsEmpty(quotes);
    }

    [TestMethod]
    public async Task GetQuotesAsync_TokenWithoutUsablePool_IsNotRequestedAgainUntilNegativeCacheExpires()
    {
        var world = new World(_ => StubHttpHandler.Json("[]"));

        var first = await world.Service.GetQuotesAsync([Pepe.Key]);
        var second = await world.Service.GetQuotesAsync([Pepe.Key]);

        Assert.IsEmpty(first);
        Assert.IsEmpty(second);
        Assert.AreEqual(1, world.RequestsContaining("/token-pairs/"), "没有可用池的结果要缓存，垃圾币不能每次刷新都重新请求");

        world.Cache.Remove(ChainTokenMarketService.NoPoolCacheKey(Pepe));
        await world.Service.GetQuotesAsync([Pepe.Key]);

        Assert.AreEqual(2, world.RequestsContaining("/token-pairs/"), "负缓存过期后要重新选池");
    }

    [TestMethod]
    public async Task GetQuotesAsync_UpstreamFailure_IsNotCachedAsNoPool()
    {
        var failing = true;
        var world = new World(_ => failing
            ? StubHttpHandler.Json("{}", HttpStatusCode.BadGateway)
            : StubHttpHandler.Json($"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)}]"));

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.Service.GetQuotesAsync([Pepe.Key]));
        Assert.IsFalse(world.Cache.TryGetValue(ChainTokenMarketService.NoPoolCacheKey(Pepe), out _), "失败不是“没有池”，不能写进负缓存");

        failing = false;
        var recovered = await world.Service.GetQuotesAsync([Pepe.Key]);

        Assert.AreEqual(PepePool, recovered[Pepe.Key].PairAddress);
    }

    [TestMethod]
    public async Task GetQuotesAsync_UpstreamFailure_Propagates()
    {
        var world = new World(_ => StubHttpHandler.Json("{}", HttpStatusCode.BadGateway));

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.Service.GetQuotesAsync([Pepe.Key]));
    }

    [TestMethod]
    public async Task GetKLineAsync_Daily_UsesPinnedPoolReturnsAscendingWithChangesAndCaches()
    {
        var world = CreateKLineWorld($"{PepePool}-0xaaaa-0xbbbb", """
            [[1795996800,3.5e-06,3.9e-06,3.4e-06,3.6e-06,2000],[1795910400,3.0e-06,3.6e-06,2.9e-06,3.5e-06,1000]]
            """);

        var first = await world.Service.GetKLineAsync(Pepe.Key, KLineType.Daily, 250);
        var second = await world.Service.GetKLineAsync(Pepe.Key, KLineType.Daily, 250);

        Assert.HasCount(2, first);
        Assert.IsLessThan(first[1].Timestamp, first[0].Timestamp);
        Assert.AreEqual(0.0000035m, first[0].Close);
        Assert.AreEqual(1000m, first[0].Volume);
        Assert.AreEqual(1000m, first[0].Amount);
        Assert.AreEqual(0.0000035m, first[1].PreClose);
        Assert.AreEqual(0.0000001m, first[1].Change);
        Assert.AreEqual(first.Count, second.Count);
        var geckoRequest = world.Handler.RequestUrls.Single(url => url.Contains("geckoterminal", StringComparison.Ordinal));
        StringAssert.Contains(geckoRequest, $"/networks/eth/pools/{PepePool}/ohlcv/day?aggregate=1&limit=250&currency=usd&token={PepeAddress}");
        Assert.AreEqual(1, world.RequestsContaining("geckoterminal"));
    }

    [TestMethod]
    public async Task GetKLineAsync_Weekly_RequestsDailyUpToLimitAndAggregatesNaturalWeeks()
    {
        // 2026-11-23 为周一；前两天在第 1 周，周一 11-30 起为第 2 周
        var world = CreateKLineWorld(PepePool, $"""
            [[{Seconds(2026, 11, 30)},4,9,3,8,30],[{Seconds(2026, 11, 24)},3,6,1,4,20],[{Seconds(2026, 11, 23)},2,5,2,3,10]]
            """);

        var weeks = await world.Service.GetKLineAsync(Pepe.Key, KLineType.Weekly, 250);

        StringAssert.Contains(world.Handler.RequestUrls.Single(url => url.Contains("geckoterminal", StringComparison.Ordinal)), "ohlcv/day?aggregate=1&limit=1000");
        Assert.HasCount(2, weeks);
        Assert.AreEqual(new DateTime(2026, 11, 23), weeks[0].Timestamp);
        Assert.AreEqual(2m, weeks[0].Open);
        Assert.AreEqual(6m, weeks[0].High);
        Assert.AreEqual(1m, weeks[0].Low);
        Assert.AreEqual(4m, weeks[0].Close);
        Assert.AreEqual(30m, weeks[0].Volume);
        Assert.AreEqual(new DateTime(2026, 11, 30), weeks[1].Timestamp);
        Assert.AreEqual(8m, weeks[1].Close);
        Assert.AreEqual(4m, weeks[1].PreClose);
        Assert.AreEqual(100m, weeks[1].PctChg);
    }

    [TestMethod]
    public void AggregateDaily_Monthly_SplitsOnCalendarMonthAndKeepsOhlcSemantics()
    {
        var daily = new List<KLineData>
        {
            Candle(new DateTime(2026, 11, 29), open: 1, high: 3, low: 1, close: 2, volume: 5),
            Candle(new DateTime(2026, 11, 30), open: 2, high: 7, low: 2, close: 6, volume: 5),
            Candle(new DateTime(2026, 12, 1), open: 6, high: 8, low: 4, close: 5, volume: 2),
        };

        var months = ChainTokenMarketService.AggregateDaily(daily, KLineType.Monthly);

        Assert.HasCount(2, months);
        Assert.AreEqual(new DateTime(2026, 11, 1), months[0].Timestamp);
        Assert.AreEqual(1m, months[0].Open);
        Assert.AreEqual(7m, months[0].High);
        Assert.AreEqual(1m, months[0].Low);
        Assert.AreEqual(6m, months[0].Close);
        Assert.AreEqual(10m, months[0].Volume);
        Assert.AreEqual(new DateTime(2026, 12, 1), months[1].Timestamp);
    }

    [TestMethod]
    public void AggregateDaily_SundayBelongsToTheWeekStartingOnPreviousMonday()
    {
        var daily = new List<KLineData>
        {
            Candle(new DateTime(2026, 11, 28), open: 1, high: 1, low: 1, close: 1, volume: 1),
            Candle(new DateTime(2026, 11, 29), open: 2, high: 2, low: 2, close: 2, volume: 1),
            Candle(new DateTime(2026, 11, 30), open: 3, high: 3, low: 3, close: 3, volume: 1),
        };

        var weeks = ChainTokenMarketService.AggregateDaily(daily, KLineType.Weekly);

        Assert.HasCount(2, weeks);
        Assert.AreEqual(new DateTime(2026, 11, 23), weeks[0].Timestamp);
        Assert.AreEqual(2m, weeks[0].Close);
        Assert.AreEqual(2m, weeks[0].Volume);
    }

    [TestMethod]
    public async Task GetKLineAsync_Minute15_RequestsMinuteAggregate()
    {
        var world = CreateKLineWorld(PepePool, "[]");

        var klines = await world.Service.GetKLineAsync(Pepe.Key, KLineType.Minute15, 200);

        Assert.IsEmpty(klines);
        StringAssert.Contains(world.Handler.RequestUrls.Single(url => url.Contains("geckoterminal", StringComparison.Ordinal)), "ohlcv/minute?aggregate=15&limit=200");
    }

    [TestMethod]
    public async Task GetKLineAsync_NoUsablePool_ReturnsEmptyWithoutCallingGeckoTerminal()
    {
        var world = new World(request => request.RequestUri!.Host.Contains("geckoterminal", StringComparison.Ordinal)
            ? throw new InvalidOperationException("没有池时不应请求 K 线")
            : StubHttpHandler.Json("[]"));

        var klines = await world.Service.GetKLineAsync(Pepe.Key, KLineType.Daily, 250);

        Assert.IsEmpty(klines);
    }

    [TestMethod]
    public async Task GetKLineAsync_PoolNotIndexedByGeckoTerminal_ReturnsEmpty()
    {
        var world = new World(request => request.RequestUri!.Host.Contains("geckoterminal", StringComparison.Ordinal)
            ? StubHttpHandler.Json("""{"errors":[{"status":"404"}]}""", HttpStatusCode.NotFound)
            : StubHttpHandler.Json($"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "1", 100_000m)}]"));

        Assert.IsEmpty(await world.Service.GetKLineAsync(Pepe.Key, KLineType.Daily, 250));
    }

    [TestMethod]
    public async Task GetKLineAsync_RateLimited_ThrowsFriendlyError()
    {
        var world = new World(request => request.RequestUri!.Host.Contains("geckoterminal", StringComparison.Ordinal)
            ? StubHttpHandler.Json("{}", HttpStatusCode.TooManyRequests)
            : StubHttpHandler.Json($"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "1", 100_000m)}]"));

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.Service.GetKLineAsync(Pepe.Key, KLineType.Daily, 250));
    }

    private static World CreateKLineWorld(string pairAddress, string ohlcvList) => new(request =>
        request.RequestUri!.Host.Contains("geckoterminal", StringComparison.Ordinal)
            ? StubHttpHandler.Json("{\"data\":{\"attributes\":{\"ohlcv_list\":" + ohlcvList + "}}}")
            : StubHttpHandler.Json($"[{PairJson("ethereum", pairAddress, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)}]"));

    private static long Seconds(int year, int month, int day) =>
        new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static KLineData Candle(DateTime time, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
        new() { Timestamp = time, Open = open, High = high, Low = low, Close = close, Volume = volume, Amount = volume };

    private static DexScreenerPair Deserialize(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<DexScreenerPair>(json)!;
}
