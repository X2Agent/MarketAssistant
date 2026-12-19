using System.Net;
using System.Text.Json;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Crypto;

/// <summary>一次发往 OKX 的请求（服务器时间同步除外），保留请求对象以便断言鉴权头。</summary>
internal sealed record OkxCall(string Method, string Path, string PathAndQuery, string Body, HttpRequestMessage Request)
{
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
}

/// <summary>
/// OKX 适配器测试夹具：把真实的 <see cref="OkxExchangeClient"/> 接到桩 HTTP 上，
/// 按"方法 + 路径（不含 query）"登记响应并记录每个请求；没登记的路径回一个合法的空数据响应。
/// 合约规格取 OKX 的真实口径（数量单位是张）：BTC 一张 0.01 币、步长 0.01 张；PEPE 一张 1000 万币、步长 1 张。
/// </summary>
internal sealed class OkxTestHost : HttpMessageHandler
{
    public const string ApiKey = "test-api-key";
    public const string SecretKey = "test-secret-key";
    public const string Passphrase = "test-passphrase";

    private const string TimePath = "/api/v5/public/time";

    private const string EmptyData = """{"code":"0","msg":"","data":[]}""";

    private const string Instruments = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","state":"live","ctVal":"0.01","ctValCcy":"BTC","ctMult":"1","lotSz":"0.01","minSz":"0.1","tickSz":"0.1"},
          {"instId":"PEPE-USDT-SWAP","state":"live","ctVal":"10000000","ctValCcy":"PEPE","ctMult":"1","lotSz":"1","tickSz":"0.00000001"}]}
        """;

    private readonly Dictionary<string, (HttpStatusCode Status, string Json)> _routes = [];
    private readonly Dictionary<string, Func<HttpRequestMessage, string>> _dynamicRoutes = [];
    private readonly List<OkxCall> _calls = [];

    public OkxTestHost(TradingMode mode = TradingMode.LiveFutures)
    {
        On("GET", TimePath, $$"""{"code":"0","msg":"","data":[{"ts":"{{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}}"}]}""");
        On("GET", "/api/v5/public/instruments", Instruments);

        var store = new Mock<ITradingCredentialStore>();
        store.Setup(s => s.GetCredentials(TradingVenue.Okx, mode))
            .Returns((ApiKey, OkxAuthService.CombineSecret(SecretKey, Passphrase)));

        // 被测代码 using 释放 HttpClient，故每次返回共享 handler 的新实例
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://www.okx.com/") });

        var auth = new OkxAuthService(store.Object, mode, factory.Object, NullLogger<OkxAuthService>.Instance);
        var account = new OkxAccountService(
            auth,
            new OkxClient(factory.Object),
            new MemoryCache(new MemoryCacheOptions()),
            factory.Object,
            NullLogger<OkxAccountService>.Instance);
        Client = new OkxExchangeClient(account, "OKX", mode != TradingMode.LiveFutures);
    }

    public OkxExchangeClient Client { get; }

    public IReadOnlyList<OkxCall> Calls => _calls;

    /// <summary>登记 "方法 路径" 的响应（路径不含 query）；后登记的覆盖先登记的。</summary>
    public void On(string method, string path, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        _routes[$"{method} {path}"] = (status, json);

    /// <summary>登记按请求内容（如分页参数）动态应答的路由；优先于固定响应。</summary>
    public void On(string method, string path, Func<HttpRequestMessage, string> respond) =>
        _dynamicRoutes[$"{method} {path}"] = respond;

    /// <summary>取某个接口的唯一一次调用；调用了零次或多次都让测试失败。</summary>
    public OkxCall Single(string method, string path) =>
        _calls.Single(call => call.Method == method && call.Path == path);

    public int CountOf(string method, string path) =>
        _calls.Count(call => call.Method == method && call.Path == path);

    /// <summary>外层 <c>code</c> 为 "0" 的响应体，<c>data</c> 为给定的若干项。</summary>
    public static string Data(params string[] items) =>
        $$"""{"code":"0","msg":"","data":[{{string.Join(',', items)}}]}""";

    /// <summary>订单详情的一项：数量按 OKX 的口径是张数。</summary>
    public static string OrderJson(
        string instrumentId, string orderId, string state, string size, string filled,
        string orderType = "market", string side = "buy", string price = "", string averagePrice = "", string clientOrderId = "") =>
        $$"""{"instId":"{{instrumentId}}","ordId":"{{orderId}}","clOrdId":"{{clientOrderId}}","side":"{{side}}","ordType":"{{orderType}}","state":"{{state}}","sz":"{{size}}","accFillSz":"{{filled}}","px":"{{price}}","avgPx":"{{averagePrice}}","fee":"-0.9","feeCcy":"USDT"}""";

    /// <summary>条件单（algo）详情的一项：数量是张数；<paramref name="childOrderIds"/> 为触发后产生的子订单。</summary>
    public static string AlgoJson(
        string algoId, string state, string size, string stopLoss = "", string takeProfit = "",
        string[]? childOrderIds = null, string clientOrderId = "MC1S", string side = "sell", string instrumentId = "BTC-USDT-SWAP")
    {
        var children = childOrderIds ?? [];
        var childList = string.Join(',', children.Select(id => $"\"{id}\""));
        return $$"""{"instId":"{{instrumentId}}","algoId":"{{algoId}}","algoClOrdId":"{{clientOrderId}}","side":"{{side}}","state":"{{state}}","sz":"{{size}}","slTriggerPx":"{{stopLoss}}","tpTriggerPx":"{{takeProfit}}","ordId":"{{children.LastOrDefault() ?? string.Empty}}","ordIdList":[{{childList}}]}""";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path != TimePath)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            _calls.Add(new OkxCall(request.Method.Method, path, request.RequestUri.PathAndQuery, body, request));
        }

        if (_dynamicRoutes.TryGetValue($"{request.Method.Method} {path}", out var respond))
            return StubHttpHandler.Json(respond(request));

        return _routes.TryGetValue($"{request.Method.Method} {path}", out var route)
            ? StubHttpHandler.Json(route.Json, route.Status)
            : StubHttpHandler.Json(EmptyData);
    }
}
