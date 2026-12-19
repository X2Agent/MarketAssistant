using System.Net;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// GeckoTerminalClient 消息层单元测试（桩 HttpMessageHandler，不访问真实网络）；响应形态取自 2026-11-29 的实测。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class GeckoTerminalClientTest
{
    private const string Pool = "0xa43fe16908251ee70ef74718545e4fe6c5ccec9f";
    private const string Token = "0x6982508145454ce325ddbe47a25d4ec3d2311933";

    private static GeckoTerminalClient CreateClient(StubHttpHandler handler) =>
        new(handler.CreateFactory(_ => new Uri("https://api.geckoterminal.com/api/v2/")), NullLogger<GeckoTerminalClient>.Instance);

    [TestMethod]
    public async Task GetOhlcvAsync_ParsesScientificNotationAndReturnsAscending()
    {
        // 接口最新在前，价格可能是科学计数法，成交量是美元
        const string json = """
            {"data":{"id":"x","type":"ohlcv_request_response","attributes":{"ohlcv_list":[
              [1795996800,3.36e-06,3.5e-06,3.2e-06,3.4e-06,125000.5],
              [1795910400,3.1e-06,3.4e-06,3.0e-06,3.36e-06,98000]
            ]}},"meta":{"base":{"symbol":"PEPE"}}}
            """;
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(json));

        var candles = await CreateClient(handler).GetOhlcvAsync("ethereum", Pool, Token, "day", 1, 250);

        Assert.HasCount(2, candles);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1795910400), candles[0].Time);
        Assert.AreEqual(0.0000031m, candles[0].Open);
        Assert.AreEqual(0.00000336m, candles[0].Close);
        Assert.AreEqual(98000m, candles[0].VolumeUsd);
        Assert.AreEqual(0.0000034m, candles[1].Close);
        Assert.AreEqual(125000.5m, candles[1].VolumeUsd);
    }

    [TestMethod]
    public async Task GetOhlcvAsync_BuildsRequestWithNetworkMappingAndTokenParameter()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"data":{"attributes":{"ohlcv_list":[]}}}"""));
        var client = CreateClient(handler);

        await client.GetOhlcvAsync("polygon", Pool, Token, "minute", 15, 200);
        await client.GetOhlcvAsync("avalanche", Pool, Token, "day", 1, 1000);

        Assert.AreEqual(
            $"https://api.geckoterminal.com/api/v2/networks/polygon_pos/pools/{Pool}/ohlcv/minute?aggregate=15&limit=200&currency=usd&token={Token}",
            handler.RequestUrls[0]);
        StringAssert.Contains(handler.RequestUrls[1], "/networks/avax/pools/");
    }

    [TestMethod]
    public async Task GetOhlcvAsync_CurveCompositePairAddress_UsesFirstSegment()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"data":{"attributes":{"ohlcv_list":[]}}}"""));

        await CreateClient(handler).GetOhlcvAsync("ethereum", $"{Pool}-0xaaaa-0xbbbb", Token, "day", 1, 10);

        StringAssert.Contains(handler.RequestUrls[0], $"/pools/{Pool}/ohlcv/");
    }

    [TestMethod]
    public async Task GetOhlcvAsync_MalformedRows_AreSkipped()
    {
        const string json = """{"data":{"attributes":{"ohlcv_list":[[1795910400,1,2],[1795996800,1,2,0.5,1.5,10]]}}}""";
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(json));

        var candles = await CreateClient(handler).GetOhlcvAsync("ethereum", Pool, Token, "day", 1, 10);

        Assert.HasCount(1, candles);
        Assert.AreEqual(1.5m, candles[0].Close);
    }

    [TestMethod]
    public async Task GetOhlcvAsync_PoolNotIndexed_ReturnsEmptyInsteadOfFailing()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"errors":[{"status":"404"}]}""", HttpStatusCode.NotFound));

        var candles = await CreateClient(handler).GetOhlcvAsync("ethereum", Pool, Token, "day", 1, 10);

        Assert.IsEmpty(candles);
    }

    [TestMethod]
    public async Task GetOhlcvAsync_RateLimited_ThrowsFriendlyError()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"status":429}""", HttpStatusCode.TooManyRequests));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => CreateClient(handler).GetOhlcvAsync("ethereum", Pool, Token, "day", 1, 10));

        StringAssert.Contains(exception.Message, "限流");
    }

    [TestMethod]
    public async Task GetOhlcvAsync_ServerError_ThrowsFriendlyError()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError));

        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => CreateClient(handler).GetOhlcvAsync("ethereum", Pool, Token, "day", 1, 10));
    }
}
