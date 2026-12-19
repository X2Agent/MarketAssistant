using System.Net;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Charts;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.Applications.Market;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Market;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 放行链上代币的交易所资产入口（搜索 / 收藏批量行情 / 详情 / K 线 / 行情速览 / 实时行情）的分叉测试。
/// 币安、DexScreener、GeckoTerminal 共用一个按主机路由的 HTTP 桩，不访问真实网络。
/// 核心验收：币安交易对的行为不变；链上代币键走 DEX；链上数据源的故障不拖垮交易所部分。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class CryptoChainTokenEntryTest
{
    private const string BinanceHost = "data-api.binance.vision";
    private const string DexScreenerHost = "api.dexscreener.com";
    private const string GeckoTerminalHost = "api.geckoterminal.com";
    private const string DeadToken = "0x1111111111111111111111111111111111111111";

    private const string ExchangeInfoJson =
        """{"symbols":[{"symbol":"PEPEUSDT","status":"TRADING","baseAsset":"PEPE","quoteAsset":"USDT"},{"symbol":"BTCUSDT","status":"TRADING","baseAsset":"BTC","quoteAsset":"USDT"}]}""";

    private static readonly CryptoAssetRef Pepe = CryptoAssetRef.Parse($"ethereum:{PepeAddress}");

    private sealed class World
    {
        public World(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            Handler = new StubHttpHandler(responder);
            var factory = Handler.CreateFactory(name => name switch
            {
                "GeckoTerminal" => new Uri($"https://{GeckoTerminalHost}/api/v2/"),
                "BinanceMarketData" => new Uri($"https://{BinanceHost}/"),
                _ => new Uri($"https://{DexScreenerHost}/")
            });
            Cache = new MemoryCache(new MemoryCacheOptions());
            ChainTokens = new ChainTokenMarketService(
                new DexScreenerClient(factory, NullLogger<DexScreenerClient>.Instance),
                new GeckoTerminalClient(factory, NullLogger<GeckoTerminalClient>.Instance),
                Cache);
            var binance = new BinanceMarketDataService(factory, NullLogger<BinanceMarketDataService>.Instance, Cache);
            AssetInfo = new CryptoAssetInfoService(
                binance,
                new CoinGeckoApiService(factory, NullLogger<CoinGeckoApiService>.Instance, Cache),
                ChainTokens,
                Mock.Of<ICryptoAliasRegistry>(),
                NullLogger<CryptoAssetInfoService>.Instance,
                Cache);
            KLines = new CryptoKLineService(binance, ChainTokens, NullLogger<CryptoKLineService>.Instance);
            Snapshots = new CryptoMarketSnapshotService(binance, ChainTokens, NullLogger<CryptoMarketSnapshotService>.Instance);
        }

        public StubHttpHandler Handler { get; }

        public MemoryCache Cache { get; }

        public ChainTokenMarketService ChainTokens { get; }

        public CryptoAssetInfoService AssetInfo { get; }

        public CryptoKLineService KLines { get; }

        public CryptoMarketSnapshotService Snapshots { get; }

        public int RequestsToHost(string host) => Handler.RequestUrls.Count(url => new Uri(url).Host == host);
    }

    /// <summary>
    /// 按主机分发：币安的交易所信息固定，其余币安端点（行情 / K 线）返回 <paramref name="binanceData"/>；
    /// DexScreener / GeckoTerminal 由各自的委托决定。
    /// </summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Route(
        Func<string, HttpResponseMessage>? dex = null,
        Func<HttpResponseMessage>? gecko = null,
        string binanceData = """[{"symbol":"BTCUSDT","openPrice":"100","highPrice":"120","lowPrice":"90","lastPrice":"110","volume":"1000","quoteVolume":"110000"}]""") =>
        request =>
        {
            var uri = request.RequestUri!;
            return uri.Host switch
            {
                BinanceHost => StubHttpHandler.Json(uri.AbsolutePath.EndsWith("exchangeInfo", StringComparison.Ordinal) ? ExchangeInfoJson : binanceData),
                DexScreenerHost => (dex ?? (_ => StubHttpHandler.Json("[]")))(uri.PathAndQuery),
                GeckoTerminalHost => (gecko ?? (() => StubHttpHandler.Json("{}")))(),
                _ => throw new InvalidOperationException($"未预期的主机：{uri.Host}")
            };
        };

    private static string PepePairsList(string priceUsd = "0.000003413") =>
        $"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", priceUsd, 5_000_000m)}]";

    /// <summary>DexScreener 桩：PEPE 有主池，其余代币无交易对。</summary>
    private static HttpResponseMessage PepeOnlyDex(string pathAndQuery) =>
        pathAndQuery.Contains(PepeAddress, StringComparison.Ordinal)
            ? StubHttpHandler.Json(PepePairsList())
            : StubHttpHandler.Json("[]");

    [TestMethod]
    public async Task SearchAsync_AppendsChainTokensAfterExchangePairs()
    {
        var world = new World(Route(dex: _ => StubHttpHandler.Json(PairsEnvelope(
            PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)))));

        var results = await world.AssetInfo.SearchAsync("pepe");

        CollectionAssert.AreEqual(
            new[] { ("PEPE", "PEPEUSDT"), ("PEPE · Ethereum", Pepe.Key) },
            results);
    }

    [TestMethod]
    public async Task SearchAsync_ChainSourceDown_StillReturnsExchangePairs()
    {
        var world = new World(Route(dex: _ => StubHttpHandler.Json("{}", HttpStatusCode.BadGateway)));

        var results = await world.AssetInfo.SearchAsync("PEPE");

        CollectionAssert.AreEqual(new[] { ("PEPE", "PEPEUSDT") }, results);
    }

    [TestMethod]
    public async Task SearchAsync_SolanaMint_ReachesChainSearchWithOriginalCase()
    {
        var world = new World(Route(dex: _ => StubHttpHandler.Json(PairsEnvelope(
            PairJson("solana", "SolPool1", BonkMint, "BONK", "SOL", "0.0000172", 3_000_000m)))));

        var results = await world.AssetInfo.SearchAsync($"  {BonkMint}  ");

        Assert.AreEqual($"solana:{BonkMint}", results.Single().Code);
        StringAssert.Contains(world.Handler.RequestUrls.Single(url => new Uri(url).Host == DexScreenerHost), $"q={BonkMint}");
    }

    [TestMethod]
    public async Task GetAssetInfosAsync_MixesExchangeAndChainTokensInRequestOrder()
    {
        var world = new World(Route(dex: PepeOnlyDex));
        var favorites = new List<FavoriteAsset>
        {
            new() { Code = Pepe.Key, Market = "Ethereum" },
            new() { Code = "BTCUSDT", Market = "Binance" },
            new() { Code = $"ethereum:{DeadToken}", Market = "Ethereum" }
        };

        var infos = await world.AssetInfo.GetAssetInfosAsync(favorites);

        Assert.HasCount(3, infos);
        Assert.AreEqual(Pepe.Key, infos[0]!.Code);
        Assert.AreEqual("PEPE · Ethereum", infos[0]!.Name);
        Assert.AreEqual("Ethereum", infos[0]!.Market);
        Assert.AreEqual("0.000003413", infos[0]!.CurrentPrice);
        Assert.AreEqual("5.50%", infos[0]!.ChangePercentage);
        Assert.AreEqual("0x6982…1933", infos[0]!.DisplayCode);

        Assert.AreEqual("BTCUSDT", infos[1]!.Code);
        Assert.AreEqual("Binance", infos[1]!.Market);
        Assert.AreEqual("110.0000", infos[1]!.CurrentPrice);

        // 没有可用交易对的代币仍保留自选条目，名称退化为「链名 + 缩写地址」
        Assert.AreEqual($"ethereum:{DeadToken}", infos[2]!.Code);
        Assert.AreEqual("Ethereum 0x1111…1111", infos[2]!.Name);
    }

    [TestMethod]
    public async Task GetAssetInfosAsync_ChainSourceDown_ExchangeItemsUnaffectedAndChainItemsFallBack()
    {
        var world = new World(Route(dex: _ => StubHttpHandler.Json("{}", HttpStatusCode.BadGateway)));
        var favorites = new List<FavoriteAsset>
        {
            new() { Code = Pepe.Key, Market = "Ethereum" },
            new() { Code = "BTCUSDT", Market = "Binance" }
        };

        var infos = await world.AssetInfo.GetAssetInfosAsync(favorites);

        Assert.AreEqual("Ethereum 0x6982…1933", infos[0]!.Name);
        Assert.IsTrue(string.IsNullOrEmpty(infos[0]!.CurrentPrice));
        Assert.AreEqual("110.0000", infos[1]!.CurrentPrice);
    }

    [TestMethod]
    public async Task GetAssetInfosAsync_OnlyChainTokens_DoesNotCallBinance()
    {
        var world = new World(Route(dex: PepeOnlyDex));

        var infos = await world.AssetInfo.GetAssetInfosAsync([new FavoriteAsset { Code = Pepe.Key, Market = "Ethereum" }]);

        Assert.AreEqual("PEPE · Ethereum", infos.Single()!.Name);
        Assert.AreEqual(0, world.RequestsToHost(BinanceHost));
    }

    [TestMethod]
    public async Task GetAssetInfoAsync_ChainToken_ReturnsQuoteAndThrowsFriendlyWhenNoPool()
    {
        var world = new World(Route(dex: PepeOnlyDex));

        var info = await world.AssetInfo.GetAssetInfoAsync(Pepe.Key);

        Assert.AreEqual("PEPE · Ethereum", info.Name);
        Assert.AreEqual("900.00K", info.MarketCap);
        Assert.AreEqual("1.00M", info.Volume24h);
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => world.AssetInfo.GetAssetInfoAsync($"ethereum:{DeadToken}"));
    }

    [TestMethod]
    public async Task GetKLineDataAsync_ChainToken_UsesDexSourceAndNeverCallsBinance()
    {
        var world = new World(Route(
            dex: _ => StubHttpHandler.Json(PepePairsList()),
            gecko: () => StubHttpHandler.Json("""{"data":{"attributes":{"ohlcv_list":[[1795996800,3.5e-06,3.9e-06,3.4e-06,3.6e-06,2000],[1795910400,3.0e-06,3.6e-06,2.9e-06,3.5e-06,1000]]}}}""")));

        var klines = await world.KLines.GetKLineDataAsync(Pepe.Key, KLineType.Daily);

        Assert.HasCount(2, klines);
        Assert.AreEqual(0.0000035m, klines[0].Close);
        Assert.AreEqual(0, world.RequestsToHost(BinanceHost));
    }

    [TestMethod]
    public async Task GetSnapshotAsync_ChainToken_ShowsLiquidityFdvAndPoolAgeInExtraMetrics()
    {
        var world = new World(Route(dex: _ => StubHttpHandler.Json(PepePairsList())));

        var snapshot = await world.Snapshots.GetSnapshotAsync(Pepe.Key);

        var metrics = snapshot!.ExtraMetrics!.ToDictionary(metric => metric.Label, metric => metric.Value);
        Assert.AreEqual("$500.00万", metrics["流动性"]);
        Assert.AreEqual("$100.00万", metrics["24h 成交额"]);
        Assert.AreEqual("$100.00万", metrics["FDV"]);
        Assert.AreEqual("$90.00万", metrics["市值"]);
        StringAssert.EndsWith(metrics["池龄"], " 天");
        Assert.AreEqual("uniswap · WETH", metrics["主池"]);
        Assert.IsTrue(snapshot.HasAnyValue);
        Assert.IsNull(snapshot.Open);
        Assert.AreEqual(0, world.RequestsToHost(BinanceHost));
    }

    [TestMethod]
    public async Task GetSnapshotAsync_ChainTokenWithoutPool_ReturnsNull()
    {
        var world = new World(Route());

        Assert.IsNull(await world.Snapshots.GetSnapshotAsync($"ethereum:{DeadToken}"));
    }

    [TestMethod]
    public async Task GetSnapshotAsync_ExchangePair_StillUsesBinanceTicker()
    {
        var world = new World(Route(binanceData: """{"symbol":"BTCUSDT","openPrice":"100","highPrice":"120","lowPrice":"90","lastPrice":"110","volume":"1000","quoteVolume":"110000","prevClosePrice":"100"}"""));

        var snapshot = await world.Snapshots.GetSnapshotAsync("BTCUSDT");

        Assert.AreEqual(120m, snapshot!.High);
        Assert.AreEqual(30m, snapshot.Amplitude);
        Assert.IsNull(snapshot.ExtraMetrics);
        Assert.AreEqual(0, world.RequestsToHost(DexScreenerHost));
    }

    [TestMethod]
    public async Task GetKLineDataAsync_NonChainKey_StillRoutesToBinance()
    {
        var world = new World(Route(binanceData: """[[1795996800000,"3","4","2","3.5","100",1795996859999,"350",10,"50","175","0"]]"""));

        var klines = await world.KLines.GetKLineDataAsync("BTCUSDT", KLineType.Daily);

        Assert.HasCount(1, klines);
        Assert.AreEqual(3.5m, klines[0].Close);
        Assert.AreEqual(0, world.RequestsToHost(DexScreenerHost));
    }

    [TestMethod]
    public async Task RealtimeQuoteService_ChainTokenSubscription_PollsDexAndRaisesPriceUpdated()
    {
        var world = new World(Route(dex: PepeOnlyDex));
        using var service = new CryptoRealtimeQuoteService(
            new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance),
            world.ChainTokens,
            NullLogger<CryptoRealtimeQuoteService>.Instance)
        {
            ChainTokenPollInterval = TimeSpan.FromMilliseconds(50)
        };
        var updated = new TaskCompletionSource<(string Code, decimal Price, decimal Change)>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PriceUpdated += (code, price, change) => updated.TrySetResult((code, price, change));

        await service.SubscribeAsync(RealtimeQuoteSubscriberKeys.AssetDetail, [$"Ethereum:{PepeAddress}"]);

        var (code, price, change) = await updated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(Pepe.Key, code);
        Assert.AreEqual(0.000003413m, price);
        Assert.AreEqual(5.5m, change);
    }

    [TestMethod]
    public async Task RealtimeQuoteService_UnsubscribeAll_StopsChainTokenUpdates()
    {
        var world = new World(Route(dex: PepeOnlyDex));
        using var service = new CryptoRealtimeQuoteService(
            new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance),
            world.ChainTokens,
            NullLogger<CryptoRealtimeQuoteService>.Instance)
        {
            ChainTokenPollInterval = TimeSpan.FromMilliseconds(50)
        };
        var updateCount = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PriceUpdated += (_, _, _) =>
        {
            Interlocked.Increment(ref updateCount);
            first.TrySetResult();
        };
        await service.SubscribeAsync(RealtimeQuoteSubscriberKeys.Favorites, [Pepe.Key]);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await service.UnsubscribeAllAsync(RealtimeQuoteSubscriberKeys.Favorites);
        // 退订瞬间可能恰有一轮在途，等它落地后再取基线
        await Task.Delay(150);
        var settled = Volatile.Read(ref updateCount);
        await Task.Delay(300);

        Assert.AreEqual(settled, Volatile.Read(ref updateCount));
    }
}
