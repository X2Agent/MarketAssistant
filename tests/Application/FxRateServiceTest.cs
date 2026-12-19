using System.Net;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Caching.Memory;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

/// <summary>USD→CNY 汇率：成功结果缓存、失败不缓存也不用假定值顶替、响应不完整当作失败。</summary>
[TestClass]
[TestCategory("Unit")]
public sealed class FxRateServiceTest
{
    private const string SuccessJson = """{"result":"success","base_code":"USD","rates":{"USD":1,"CNY":7.2345,"EUR":0.9}}""";

    private static FxRateService CreateService(StubHttpHandler handler) =>
        new(handler.CreateFactory(_ => new Uri("https://open.er-api.com/")), new MemoryCache(new MemoryCacheOptions()));

    [TestMethod]
    public async Task GetUsdToCnyAsync_ParsesRateAndServesSecondCallFromCache()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(SuccessJson));
        var service = CreateService(handler);

        var first = await service.GetUsdToCnyAsync();
        var second = await service.GetUsdToCnyAsync();

        Assert.AreEqual(7.2345m, first);
        Assert.AreEqual(first, second);
        Assert.HasCount(1, handler.RequestUrls);
        Assert.EndsWith("/v6/latest/USD", handler.RequestUrls[0]);
    }

    [TestMethod]
    public async Task GetUsdToCnyAsync_Failure_IsNotCachedAndNextCallRetries()
    {
        var failing = true;
        var handler = new StubHttpHandler(_ => failing ? StubHttpHandler.Json("{}", HttpStatusCode.BadGateway) : StubHttpHandler.Json(SuccessJson));
        var service = CreateService(handler);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => service.GetUsdToCnyAsync());
        failing = false;
        var recovered = await service.GetUsdToCnyAsync();

        Assert.AreEqual(7.2345m, recovered);
        Assert.HasCount(2, handler.RequestUrls);
    }

    [TestMethod]
    [DataRow("""{"result":"error","error-type":"unsupported-code"}""")]
    [DataRow("""{"result":"success","rates":{"USD":1}}""")]
    [DataRow("""{"result":"success","rates":{"CNY":0}}""")]
    public async Task GetUsdToCnyAsync_IncompleteResponse_ThrowsInsteadOfGuessing(string json)
    {
        var service = CreateService(new StubHttpHandler(_ => StubHttpHandler.Json(json)));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => service.GetUsdToCnyAsync());

        Assert.Contains("汇率", exception.Message);
    }
}
