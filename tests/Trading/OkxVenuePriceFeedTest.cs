using System.Text.Json;
using System.Threading.Channels;
using MarketAssistant.Services.Trading.Exchanges.PriceFeeds;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Trading;

/// <summary>
/// OKX 价格源（同时覆盖原生 WebSocket 价格源基类的连接生命周期）：订阅差量、价格口径、断线重连与事件、心跳与静默判死。
/// 全部跑在回环假服务端上，不联网。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class OkxVenuePriceFeedTest
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoEventWait = TimeSpan.FromMilliseconds(400);

    private static OkxVenuePriceFeed CreateFeed(FakeWebSocketServer server, TimeSpan? heartbeatInterval = null) =>
        new(
            TradingMode.LiveFutures,
            server.Endpoint,
            NullLogger<OkxVenuePriceFeed>.Instance,
            heartbeatInterval,
            reconnectDelay: TimeSpan.FromMilliseconds(50));

    private static string Ticker(string instrumentId, string last) =>
        $$"""{"arg":{"channel":"tickers","instId":"{{instrumentId}}"},"data":[{"instType":"SWAP","instId":"{{instrumentId}}","last":"{{last}}"}]}""";

    /// <summary>解析订阅请求：返回 (op, 合约集合)，并断言每个参数都是 tickers 频道。</summary>
    private static (string Operation, HashSet<string> Instruments) ParseRequest(string request)
    {
        using var document = JsonDocument.Parse(request);
        var root = document.RootElement;
        var instruments = new HashSet<string>();
        foreach (var arg in root.GetProperty("args").EnumerateArray())
        {
            Assert.AreEqual("tickers", arg.GetProperty("channel").GetString());
            instruments.Add(arg.GetProperty("instId").GetString()!);
        }

        return (root.GetProperty("op").GetString()!, instruments);
    }

    private static async Task<T> NextAsync<T>(Channel<T> channel) =>
        await channel.Reader.ReadAsync().AsTask().WaitAsync(Wait);

    [TestMethod]
    public async Task Subscribe_ShouldRequestMappedInstrumentsAndPublishTheLastPriceUnderTheAppSymbol()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var prices = Channel.CreateUnbounded<(string Symbol, decimal Price)>();
        feed.PriceUpdated += (symbol, price) => prices.Writer.TryWrite((symbol, price));

        await feed.SubscribeAsync("monitor", ["btcusdt", "ETHUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        var (operation, instruments) = ParseRequest(await connection.ReceiveTextAsync());
        await connection.SendTextAsync(Ticker("BTC-USDT-SWAP", "42766.9"));
        var update = await NextAsync(prices);

        Assert.AreEqual("subscribe", operation);
        CollectionAssert.AreEquivalent(new[] { "BTC-USDT-SWAP", "ETH-USDT-SWAP" }, instruments.ToArray());
        Assert.AreEqual(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures), feed.Environment);
        Assert.AreEqual(("BTCUSDT", 42766.9m), update, "推送的合约名要还原成应用内部符号，价格取 last");
    }

    [TestMethod]
    public async Task SubscriptionChanges_ShouldSendOnlyTheDifferenceOnTheOpenConnection()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        await feed.SubscribeAsync("monitor", ["BTCUSDT", "ETHUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var removal = ParseRequest(await connection.ReceiveTextAsync());
        await feed.SubscribeAsync("alerts", ["SOLUSDT"]);
        var addition = ParseRequest(await connection.ReceiveTextAsync());

        Assert.AreEqual("unsubscribe", removal.Operation);
        CollectionAssert.AreEqual(new[] { "ETH-USDT-SWAP" }, removal.Instruments.ToArray());
        Assert.AreEqual("subscribe", addition.Operation);
        CollectionAssert.AreEqual(new[] { "SOL-USDT-SWAP" }, addition.Instruments.ToArray());
    }

    [TestMethod]
    public async Task AnotherSubscribersInstrument_ShouldStaySubscribedWhenOneSubscriberLeaves()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        await feed.SubscribeAsync("alerts", ["BTCUSDT", "ETHUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        var initial = await ReadSubscribedInstrumentsAsync(connection, expected: 2);

        await feed.UnsubscribeAllAsync("alerts");
        var removal = ParseRequest(await connection.ReceiveTextAsync());

        CollectionAssert.AreEquivalent(new[] { "BTC-USDT-SWAP", "ETH-USDT-SWAP" }, initial.ToArray());
        Assert.AreEqual("unsubscribe", removal.Operation);
        CollectionAssert.AreEqual(new[] { "ETH-USDT-SWAP" }, removal.Instruments.ToArray(), "BTC 仍被 monitor 订阅，不得退订");
    }

    [TestMethod]
    public async Task ConnectionLoss_ShouldRaiseInterruptedThenReconnectResubscribeAndRaiseRestored()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var events = Channel.CreateUnbounded<string>();
        feed.ConnectionInterrupted += () => events.Writer.TryWrite("interrupted");
        feed.ConnectionRestored += () => events.Writer.TryWrite("restored");
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var first = await server.AcceptConnectionAsync();
        await first.ReceiveTextAsync();

        first.Drop();
        var interrupted = await NextAsync(events);
        var second = await server.AcceptConnectionAsync();
        var resubscribe = ParseRequest(await second.ReceiveTextAsync());
        var restored = await NextAsync(events);

        Assert.AreEqual("interrupted", interrupted);
        Assert.AreEqual("restored", restored);
        Assert.AreEqual("subscribe", resubscribe.Operation);
        CollectionAssert.AreEqual(new[] { "BTC-USDT-SWAP" }, resubscribe.Instruments.ToArray(), "重连后订阅意图要从头同步");
    }

    [TestMethod]
    public async Task UnsubscribeAll_ShouldCloseTheConnectionWithoutRaisingInterruptedOrReconnecting()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var events = Channel.CreateUnbounded<string>();
        feed.ConnectionInterrupted += () => events.Writer.TryWrite("interrupted");
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        await feed.UnsubscribeAllAsync("monitor");
        await connection.WaitUntilClosedAsync();

        Assert.IsNull(await server.TryAcceptConnectionAsync(NoEventWait), "主动断开后不应重连");
        Assert.IsFalse(events.Reader.TryRead(out _), "主动断开不是中断，不得上报");
    }

    [TestMethod]
    public async Task SilentConnection_ShouldBePingedAndThenTreatedAsDead()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server, heartbeatInterval: TimeSpan.FromMilliseconds(50));
        var events = Channel.CreateUnbounded<string>();
        feed.ConnectionInterrupted += () => events.Writer.TryWrite("interrupted");
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        var heartbeat = await connection.ReceiveTextAsync();
        // 服务端始终不回 pong 也不推价格：超过 3 个心跳间隔没有任何消息就判定连接已死并重连
        var interrupted = await NextAsync(events);
        var reconnected = await server.AcceptConnectionAsync();

        Assert.AreEqual("ping", heartbeat);
        Assert.AreEqual("interrupted", interrupted);
        Assert.IsNotNull(reconnected);
    }

    [TestMethod]
    public async Task Messages_ShouldIgnoreHeartbeatAcksEventsAndInstrumentsNobodySubscribed()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);
        var prices = Channel.CreateUnbounded<(string Symbol, decimal Price)>();
        feed.PriceUpdated += (symbol, price) => prices.Writer.TryWrite((symbol, price));
        await feed.SubscribeAsync("monitor", ["BTCUSDT"]);
        var connection = await server.AcceptConnectionAsync();
        await connection.ReceiveTextAsync();

        await connection.SendTextAsync("pong");
        await connection.SendTextAsync("""{"event":"subscribe","arg":{"channel":"tickers","instId":"BTC-USDT-SWAP"}}""");
        await connection.SendTextAsync("""{"event":"error","code":"60018","msg":"instId doesn't exist"}""");
        await connection.SendTextAsync("""{"event":"notice","code":"64010","msg":"port retired"}""");
        await connection.SendTextAsync(Ticker("ETH-USDT-SWAP", "1300"));
        await connection.SendTextAsync(Ticker("BTC-USDT-SWAP", ""));
        await connection.SendTextAsync(Ticker("BTC-USDT-SWAP", "42000"));
        var first = await NextAsync(prices);

        Assert.AreEqual(("BTCUSDT", 42000m), first, "只有被订阅且价格可解析的 tick 才会发布");
        Assert.IsFalse(prices.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task UnsupportedSymbols_ShouldBeSkippedWithoutOpeningAConnection()
    {
        await using var server = new FakeWebSocketServer();
        await using var feed = CreateFeed(server);

        await feed.SubscribeAsync("monitor", ["BTCUSD", "BTCUSDC"]);

        Assert.IsNull(await server.TryAcceptConnectionAsync(NoEventWait), "没有任何可订阅标的时不应连接");
    }

    [TestMethod]
    public void EndpointOf_ShouldPointLiveAndSimulatedTradingAtTheirOwnHosts()
    {
        var live = OkxVenuePriceFeed.EndpointOf(TradingMode.LiveFutures);
        var simulated = OkxVenuePriceFeed.EndpointOf(TradingMode.FuturesTestnet);

        Assert.AreEqual("ws.okx.com", live.Host);
        Assert.AreEqual("wspap.okx.com", simulated.Host, "模拟盘有自己的公共行情主机与价格，读到实盘价会让模拟策略与模拟成交脱节");
        Assert.AreEqual(443, live.Port, "8443 端口已被官方宣布下线");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => OkxVenuePriceFeed.EndpointOf(TradingMode.LiveSpot));
    }

    /// <summary>订阅请求可能被拆成多条（每条最多若干合约）：累计读到期望数量为止。</summary>
    private static async Task<HashSet<string>> ReadSubscribedInstrumentsAsync(FakeWebSocketConnection connection, int expected)
    {
        var instruments = new HashSet<string>();
        while (instruments.Count < expected)
            instruments.UnionWith(ParseRequest(await connection.ReceiveTextAsync()).Instruments);

        return instruments;
    }
}
