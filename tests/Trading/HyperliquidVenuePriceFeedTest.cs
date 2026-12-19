using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MarketAssistant.Services.Trading.Exchanges.PriceFeeds;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Trading;

/// <summary>
/// Hyperliquid 价格源：全市场 fastAssetCtxs 频道只订阅一次、本地按币种过滤，消息体是 base64 的 DEFLATE 压缩 JSON，
/// 价格口径取中间价（空盘口跳过）。基类的重连与心跳行为见 <see cref="OkxVenuePriceFeedTest"/>。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HyperliquidVenuePriceFeedTest
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoEventWait = TimeSpan.FromMilliseconds(400);

    private static HyperliquidVenuePriceFeed CreateFeed(FakeWebSocketServer server, TimeSpan? heartbeatInterval = null) =>
        new(
            TradingMode.LiveFutures,
            server.Endpoint,
            NullLogger<HyperliquidVenuePriceFeed>.Instance,
            heartbeatInterval,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

    /// <summary>按线上协议封装一条 fastAssetCtxs 推送：JSON → 原始 DEFLATE（无 zlib / gzip 头）→ base64。</summary>
    private static string ContextsFrame(string contextsJson)
    {
        using var compressed = new MemoryStream();
        using (var deflate = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(contextsJson));

        return $$"""{"channel":"fastAssetCtxs","data":"{{Convert.ToBase64String(compressed.ToArray())}}"}""";
    }

    private static async Task<T> NextAsync<T>(Channel<T> channel) =>
        await channel.Reader.ReadAsync().AsTask().WaitAsync(Wait);

    [TestMethod]
    public async Task Connect_ShouldSubscribeToTheGlobalChannelAndPublishMidPricesOfSubscribedCoinsOnly()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var prices = Channel.CreateUnbounded<(string Symbol, decimal Price)>();
        feed.PriceUpdated += (symbol, price) => prices.Writer.TryWrite((symbol, price));

        await feed.SubscribeAsync("monitor", ["BTCUSDT", "ETHUSDT", "SOLUSDT", "DOGEUSD"]);
        var connection = await server.AcceptConnectionAsync();
        using var subscribe = JsonDocument.Parse(await connection.ReceiveTextAsync());
        // 首条是全量快照：含未订阅币种、其他 dex 的带前缀键、空盘口（midPx 为 null）与根本没有 midPx 的币种
        await connection.SendTextAsync(ContextsFrame("""
            {"BTC":{"markPx":"97500.5","midPx":"97500.25"},"ETH":{"markPx":"3000","midPx":null},
             "SOL":{"markPx":"150"},"DOGE":{"midPx":"0.2"},"xyz:NVDA":{"midPx":"900"}}
            """));
        // 之后只推变化的币种与字段
        await connection.SendTextAsync(ContextsFrame("""{"BTC":{"midPx":"97510"},"ETH":{"midPx":"3001.5"}}"""));
        var received = new[] { await NextAsync(prices), await NextAsync(prices), await NextAsync(prices) };

        Assert.AreEqual("subscribe", subscribe.RootElement.GetProperty("method").GetString());
        Assert.AreEqual("fastAssetCtxs", subscribe.RootElement.GetProperty("subscription").GetProperty("type").GetString());
        Assert.AreEqual(PriceKind.Mid, feed.PriceKind);
        Assert.AreEqual(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures), feed.Environment);
        CollectionAssert.AreEqual(
            new[] { ("BTCUSDT", 97500.25m), ("BTCUSDT", 97510m), ("ETHUSDT", 3001.5m) },
            received,
            "空盘口、无 midPx、未订阅的币种与其他 dex 的键都不应发布；价格取中间价并还原成应用符号");
        Assert.IsFalse(prices.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task AddingASubscriberLater_ShouldNeedNoWireTrafficBecauseFilteringIsLocal()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var prices = Channel.CreateUnbounded<(string Symbol, decimal Price)>();
        feed.PriceUpdated += (symbol, price) => prices.Writer.TryWrite((symbol, price));
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        await feed.SubscribeAsync("alerts", ["SOLUSDT"]);
        await connection.SendTextAsync(ContextsFrame("""{"SOL":{"midPx":"151.5"},"BTC":{"midPx":"97000"}}"""));
        var received = new[] { await NextAsync(prices), await NextAsync(prices) };

        CollectionAssert.AreEquivalent(new[] { ("SOLUSDT", 151.5m), ("BTCUSDT", 97000m) }, received);
        Assert.IsNull(await server.TryAcceptConnectionAsync(NoEventWait), "新增订阅不应触发重连");
    }

    [TestMethod]
    public async Task Heartbeat_ShouldSendMethodPingAndKeepTheConnectionWhenPongsArrive()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server, heartbeatInterval: TimeSpan.FromMilliseconds(500));
        var prices = Channel.CreateUnbounded<(string Symbol, decimal Price)>();
        var interrupted = Channel.CreateUnbounded<bool>();
        feed.PriceUpdated += (symbol, price) => prices.Writer.TryWrite((symbol, price));
        feed.ConnectionInterrupted += () => interrupted.Writer.TryWrite(true);
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        var heartbeat = await connection.ReceiveTextAsync();
        // 总时长（2s）超过「3 个心跳间隔」（1.5s）：连接能活下来只可能是因为 pong 应答被算作有消息；
        // 间隔取 500ms 而不是更短，是为了整套测试并行跑、线程被挤占时 pong 稍晚也不会被误判为死连接
        for (var i = 0; i < 20; i++)
        {
            await connection.SendTextAsync("""{"channel":"pong"}""");
            await Task.Delay(100);
        }

        await connection.SendTextAsync(ContextsFrame("""{"BTC":{"midPx":"96000"}}"""));
        var update = await NextAsync(prices);

        Assert.AreEqual("""{"method":"ping"}""", heartbeat);
        Assert.AreEqual(("BTCUSDT", 96000m), update);
        Assert.IsFalse(interrupted.Reader.TryRead(out _), "持续有 pong 应答时连接不应被判死");
    }

    [TestMethod]
    public async Task SymbolsWithoutAHyperliquidCoin_ShouldBeSkippedWithoutOpeningAConnection()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);

        await feed.SubscribeAsync("monitor", ["USDT", "BTCUSDC", "BTCUSD"]);

        Assert.IsNull(await server.TryAcceptConnectionAsync(NoEventWait), "没有任何可订阅标的时不应连接");
    }

    [TestMethod]
    public void EndpointOf_ShouldPointMainnetAndTestnetAtTheirOwnHosts()
    {
        var mainnet = HyperliquidVenuePriceFeed.EndpointOf(TradingMode.LiveFutures);
        var testnet = HyperliquidVenuePriceFeed.EndpointOf(TradingMode.FuturesTestnet);

        Assert.AreEqual("api.hyperliquid.xyz", mainnet.Host);
        Assert.AreEqual("api.hyperliquid-testnet.xyz", testnet.Host, "测试网价格与主网不同，接错会让测试单读到真实价格");
        Assert.AreEqual("/ws", mainnet.AbsolutePath);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => HyperliquidVenuePriceFeed.EndpointOf(TradingMode.LiveSpot));
    }
}
