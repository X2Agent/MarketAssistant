using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using CryptoExchange.Net.Web3;
using HyperLiquid.Net;
using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Crypto;

/// <summary>一次发往 Hyperliquid 的请求；<see cref="Route"/> 是「info:查询类型」或「exchange:动作类型」。</summary>
internal sealed record HyperliquidCall(string Route, string Body)
{
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);

    /// <summary>下单请求里的第一笔订单。</summary>
    public JsonElement FirstOrder => Json.GetProperty("action").GetProperty("orders")[0];
}

/// <summary>
/// Hyperliquid 适配器测试夹具：把真实的 <see cref="HyperliquidExchangeClient"/>（含真实 SDK 与签名）接到桩 HTTP 上，
/// 按路由登记响应并记录每个请求；没登记的路由回一个合法的空数据响应。
/// 默认行情：BTC（数量 5 位小数、最高 40 倍、中间价 60000）、ETH（4 位、25 倍、3000），
/// 另有 HL 独有的 kPEPE 与已下架的 OLDCOIN；币安标记价可通过 <see cref="BinanceMarkPrices"/> 调整。
/// 钱包全部是每次运行随机生成的，不写死任何私钥。
/// </summary>
internal sealed class HyperliquidTestHost : HttpMessageHandler
{
    private const string Universe = """
        [{"name":"BTC","szDecimals":5,"maxLeverage":40,"marginTableId":40},
         {"name":"ETH","szDecimals":4,"maxLeverage":25,"marginTableId":25},
         {"name":"kPEPE","szDecimals":0,"maxLeverage":10,"marginTableId":10},
         {"name":"OLDCOIN","szDecimals":2,"maxLeverage":3,"marginTableId":3,"isDelisted":true}]
        """;

    private const string SpotMeta = """
        {"tokens":[{"name":"USDC","szDecimals":8,"weiDecimals":8,"index":0,"tokenId":"0x6d1e7cde53ba9467b783cb7c530ce054","isCanonical":true,"evmContract":null,"fullName":null}],"universe":[]}
        """;

    private const string OneWayAccount = """
        {"marginSummary":{"accountValue":"1012.5","totalNtlPos":"600.0","totalRawUsd":"1000.0","totalMarginUsed":"60.0"},
         "crossMarginSummary":{"accountValue":"1012.5","totalNtlPos":"600.0","totalRawUsd":"1000.0","totalMarginUsed":"60.0"},
         "crossMaintenanceMarginUsed":"3.0","withdrawable":"900.0","time":1700000000000,
         "assetPositions":[{"type":"oneWay","position":{"coin":"BTC","szi":"-0.01","leverage":{"type":"isolated","value":10,"rawUsd":"60.0"},
           "entryPx":"61000.0","positionValue":"600.0","unrealizedPnl":"12.5","returnOnEquity":"0.2","liquidationPx":"66500.0",
           "marginUsed":"60.0","maxLeverage":40,"cumFunding":{"allTime":"0.0","sinceOpen":"0.0","sinceChange":"0.0"}}}]}
        """;

    private readonly Dictionary<string, (HttpStatusCode Status, string Json)> _routes = [];
    private readonly Dictionary<string, Func<HyperliquidCall, string>> _dynamicRoutes = [];
    private readonly Dictionary<string, Exception> _failures = [];
    private readonly List<HyperliquidCall> _calls = [];
    private readonly TemporaryDirectory _directory = new();

    /// <param name="verifyAgainstBinance">与生产一致：主网为 true，测试网为 false（不核对币安标记价）。夹具的客户端按测试网模式构建，只为共用同一套凭证分区。</param>
    public HyperliquidTestHost(bool credentialsConfigured = true, bool verifyAgainstBinance = true)
    {
        AccountAddress = "0x" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        AgentPrivateKey = "0x" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        AgentAddress = EthKey.FromPrivateKey(AgentPrivateKey).PublicAddress;

        On("info:metaAndAssetCtxs", MetaAndAssetContexts());
        On("info:allPerpMetas", $$"""[{"universe":{{Universe}},"marginTables":[],"collateralToken":0}]""");
        On("info:spotMeta", SpotMeta);
        On("info:userAbstraction", "\"default\"");
        On("info:clearinghouseState", OneWayAccount);
        On("info:extraAgents", $$"""[{"name":"agent","address":"{{AgentAddress.ToLowerInvariant()}}","validUntil":1900000000000}]""");
        On("info:frontendOpenOrders", "[]");
        On("info:userFills", "[]");
        On("info:orderStatus", OrderStatusJson("open", 9001));
        On("exchange:order", PlacedResting(9001));
        On("exchange:cancel", """{"status":"ok","response":{"type":"cancel","data":{"statuses":["success"]}}}""");
        On("exchange:updateLeverage", """{"status":"ok","response":{"type":"default"}}""");

        BinanceMarkPrices = new Dictionary<string, string>
        {
            ["BTCUSDT"] = "60060.00",
            ["ETHUSDT"] = "3001.00",
            ["OLDCOINUSDT"] = "1.00"
        };
        var binance = new StubHttpHandler(request =>
        {
            var symbol = HttpUtility.ParseQueryString(request.RequestUri!.Query)["symbol"]!;
            return BinanceMarkPrices.TryGetValue(symbol, out var markPrice)
                ? StubHttpHandler.Json($$"""{"symbol":"{{symbol}}","markPrice":"{{markPrice}}","lastFundingRate":"0.0001","nextFundingTime":1700000000000}""")
                : StubHttpHandler.Json("""{"code":-1121,"msg":"Invalid symbol."}""", HttpStatusCode.BadRequest);
        });
        var marketData = new BinanceMarketDataService(
            binance.CreateFactory(_ => new Uri("https://fapi.binance.com")),
            NullLogger<BinanceMarketDataService>.Instance,
            new MemoryCache(new MemoryCacheOptions()));

        // 每个夹具独占一个环境名：SDK 的合约元数据缓存按环境名全局共享，共用会让用例互相污染
        var environment = HyperLiquidEnvironment.CreateCustom($"hl-test-{Guid.NewGuid():N}", "https://hl.test", "wss://hl.test/ws");
        var sdkClient = HyperliquidSdk.CreateClient(
            environment, new HttpClient(this, disposeHandler: false), NullLoggerFactory.Instance, rateLimiterEnabled: false);

        var schema = new TradingSchemaInitializer(NullLogger.Instance, Path.Combine(_directory.Path, "trading.db"));
        ClientOrderIds = new HyperliquidClientOrderIds(
            async ct =>
            {
                await schema.EnsureSchemaInitializedAsync();
                return await schema.CreateConnectionAsync(ct);
            },
            TradingEnvironmentKeys.HyperliquidFuturesTestnet);

        Credential = credentialsConfigured ? new HyperliquidCredential(AccountAddress, AgentPrivateKey) : null;
        var credentialStore = new Mock<IHyperliquidCredentialStore>();
        credentialStore.Setup(store => store.Load(TradingMode.FuturesTestnet)).Returns(() => Credential);

        Client = new HyperliquidExchangeClient(
            sdkClient, TradingMode.FuturesTestnet, credentialStore.Object,
            new HyperliquidMarkets(sdkClient, marketData, verifyAgainstBinance), ClientOrderIds);
    }

    /// <summary>主账户地址（随机）。</summary>
    public string AccountAddress { get; }

    /// <summary>Agent 钱包私钥（随机，只在本进程存在）。</summary>
    public string AgentPrivateKey { get; }

    public string AgentAddress { get; }

    /// <summary>当前生效的凭证；置空即模拟「尚未配置」。</summary>
    public HyperliquidCredential? Credential { get; set; }

    public HyperliquidExchangeClient Client { get; }

    public HyperliquidClientOrderIds ClientOrderIds { get; }

    /// <summary>币安永续标记价（键为 BTCUSDT 形式），不在表里的交易对按 -1121「交易对不存在」应答。</summary>
    public Dictionary<string, string> BinanceMarkPrices { get; }

    public IReadOnlyList<HyperliquidCall> Calls => _calls;

    /// <summary>登记路由的响应；后登记的覆盖先登记的。</summary>
    public void On(string route, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        _routes[route] = (status, json);

    /// <summary>登记按请求内容动态应答的路由（如翻页：按请求里的 startTime 回不同的页），优先于固定响应。</summary>
    public void On(string route, Func<HyperliquidCall, string> respond) =>
        _dynamicRoutes[route] = respond;

    /// <summary>让某个路由在传输层失败（模拟断网 / 超时），异常原样抛给 HttpClient。</summary>
    public void OnTransportFailure(string route, Exception? exception = null) =>
        _failures[route] = exception ?? new HttpRequestException("simulated network failure");

    /// <summary>取某个路由的唯一一次调用；零次或多次都让测试失败。</summary>
    public HyperliquidCall Single(string route) => _calls.Single(call => call.Route == route);

    public int CountOf(string route) => _calls.Count(call => call.Route == route);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _directory.Dispose();

        base.Dispose(disposing);
    }

    // ---------- 响应体构造 ----------

    /// <summary>下单成功（挂单）。</summary>
    public static string PlacedResting(long orderId) =>
        PlacedStatus(new { resting = new { oid = orderId } });

    /// <summary>下单成功（立即成交）。</summary>
    public static string PlacedFilled(long orderId, string size, string averagePrice) =>
        PlacedStatus(new { filled = new { totalSz = size, avgPx = averagePrice, oid = orderId } });

    /// <summary>交易所按单笔拒绝订单（HTTP 200，外层 status 仍是 ok，错误在 statuses 里）。</summary>
    public static string PlacedRejected(string message) =>
        PlacedStatus(new { error = message });

    /// <summary>一笔订单的详情对象（<c>orderStatus</c> 与 <c>frontendOpenOrders</c> 共用）。</summary>
    public static string OrderBody(
        long orderId, string side = "B", string size = "0.01234", string remaining = "0.01234",
        string orderType = "Limit", string? cloid = null, string coin = "BTC", string price = "60000.0",
        string triggerPrice = "0.0", bool reduceOnly = false)
    {
        var isTrigger = orderType.StartsWith("Stop", StringComparison.Ordinal) || orderType.StartsWith("Take", StringComparison.Ordinal);
        return Json(new
        {
            coin,
            side,
            limitPx = price,
            sz = remaining,
            oid = orderId,
            timestamp = 1700000000000,
            triggerCondition = "N/A",
            isTrigger,
            triggerPx = triggerPrice,
            children = Array.Empty<object>(),
            isPositionTpsl = false,
            reduceOnly,
            orderType,
            origSz = size,
            tif = isTrigger ? null : "Gtc",
            cloid
        });
    }

    /// <summary><c>orderStatus</c> 应答：<paramref name="status"/> 是交易所的状态串（open / filled / canceled …）。</summary>
    public static string OrderStatusJson(string status, long orderId, string? orderBody = null) =>
        Json(new
        {
            status = "order",
            order = new
            {
                order = JsonSerializer.Deserialize<JsonElement>(orderBody ?? OrderBody(orderId)),
                status,
                statusTimestamp = 1700000000000
            }
        });

    public static string FillJson(long orderId, string price, string size, string fee, string side = "B", string coin = "BTC") =>
        Json(new
        {
            coin,
            px = price,
            sz = size,
            side,
            time = 1700000000000,
            startPosition = "0.0",
            dir = "Open Long",
            closedPnl = "0.0",
            hash = "0x00",
            oid = orderId,
            crossed = true,
            fee,
            tid = orderId,
            feeToken = "USDC",
            cloid = (string?)null
        });

    public static string ArrayOf(params string[] items) => $"[{string.Join(',', items)}]";

    private static string PlacedStatus(object status) =>
        Json(new { status = "ok", response = new { type = "order", data = new { statuses = new[] { status } } } });

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string MetaAndAssetContexts() =>
        $$"""[{"universe":{{Universe}},"marginTables":[],"collateralToken":0},{{ArrayOf(Ticker("60000.0"), Ticker("3000.0"), Ticker("0.01"), Ticker("1.0"))}}]""";

    private static string Ticker(string price) =>
        $$"""{"funding":"0.0000125","openInterest":"100","prevDayPx":"{{price}}","dayNtlVlm":"1000000","premium":"0","oraclePx":"{{price}}","markPx":"{{price}}","midPx":"{{price}}","impactPxs":["{{price}}","{{price}}"]}""";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var route = RouteOf(request.RequestUri!.AbsolutePath, body);

        // 下单前的白名单与账户模式查询是并发的，记录要加锁
        var call = new HyperliquidCall(route, body);
        lock (_calls)
            _calls.Add(call);

        if (_failures.TryGetValue(route, out var failure))
            throw failure;

        if (_dynamicRoutes.TryGetValue(route, out var respond))
            return StubHttpHandler.Json(respond(call));

        return _routes.TryGetValue(route, out var response)
            ? StubHttpHandler.Json(response.Json, response.Status)
            : StubHttpHandler.Json("[]");
    }

    private static string RouteOf(string path, string body)
    {
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        return path.Trim('/') switch
        {
            "info" => $"info:{json.GetProperty("type").GetString()}",
            "exchange" => $"exchange:{json.GetProperty("action").GetProperty("type").GetString()}",
            _ => throw new InvalidOperationException($"测试桩没有为路径 {path} 登记路由")
        };
    }
}
