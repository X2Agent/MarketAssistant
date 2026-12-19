using System.Net;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Caching.Memory;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// HyperliquidClient 消息层单元测试（桩 HttpMessageHandler，不访问真实网络）。
/// 夹具取自 /info metaAndAssetCtxs 的真实响应形态：[ { universe }, [与 universe 同序的指标] ]。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class HyperliquidClientTest
{
    private const string Table = """
        [
          {"universe":[
            {"szDecimals":5,"name":"BTC","maxLeverage":40,"marginTableId":56},
            {"szDecimals":0,"name":"kPEPE","maxLeverage":10,"marginTableId":52},
            {"szDecimals":1,"name":"MATIC","maxLeverage":20,"marginTableId":20,"isDelisted":true}
          ]},
          [
            {"funding":"-0.0000102776","openInterest":"36237.20674","prevDayPx":"59561.0","markPx":"58576.0","oraclePx":"58611.9","premium":"-0.0005613195"},
            {"funding":"-0.0000309701","openInterest":"4575359194.0","prevDayPx":"0.003447","markPx":"0.003299","oraclePx":"0.003301","premium":"-0.0003029385"},
            {"funding":"0.0000125","openInterest":"1000.0","prevDayPx":"0.1","markPx":"0.1","oraclePx":"0.1","premium":"0"}
          ]
        ]
        """;

    private static (HyperliquidClient Client, StubHttpHandler Handler) CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpHandler(responder);
        var factory = handler.CreateFactory(_ => new Uri("https://api.hyperliquid.xyz/"));
        return (new HyperliquidClient(factory, new MemoryCache(new MemoryCacheOptions())), handler);
    }

    [TestMethod]
    public async Task GetPerpAsync_ReadsHourlyFundingOpenInterestAndMarkPrice()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(Table));

        var btc = await client.GetPerpAsync("BTC");

        Assert.AreEqual("BTC", btc!.Name);
        Assert.AreEqual(-0.0000102776m, btc.HourlyFundingRate);
        Assert.AreEqual(36237.20674m, btc.OpenInterest);
        Assert.AreEqual(58576.0m, btc.MarkPrice);
        Assert.AreEqual(36237.20674m * 58576.0m, btc.OpenInterestUsd);
        Assert.AreEqual("https://api.hyperliquid.xyz/info", handler.RequestUrls.Single());
        Assert.AreEqual("""{"type":"metaAndAssetCtxs"}""", handler.RequestBodies.Single());
    }

    [TestMethod]
    public async Task GetPerpAsync_ThousandContractKeepsKPrefixAndContractUnits()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(Table));

        var kPepe = await client.GetPerpAsync("kPEPE");

        Assert.AreEqual(4575359194.0m, kPepe!.OpenInterest);
        Assert.AreEqual(0.003299m, kPepe.MarkPrice);
    }

    [TestMethod]
    [DataRow("MATIC", DisplayName = "已下架合约不能当作在线合约")]
    [DataRow("PEPE", DisplayName = "千倍合约必须带 k 前缀")]
    [DataRow("btc", DisplayName = "合约名区分大小写")]
    public async Task GetPerpAsync_MissingOrDelistedContract_ReturnsNull(string name)
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(Table));

        Assert.IsNull(await client.GetPerpAsync(name));
    }

    [TestMethod]
    public async Task GetPerpAsync_WithinCacheWindow_PostsOnlyOnceForAnyContract()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(Table));

        await client.GetPerpAsync("BTC");
        await client.GetPerpAsync("kPEPE");
        await client.GetPerpAsync("PEPE");

        Assert.HasCount(1, handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetPerpAsync_ServerError_ThrowsAndIsNotCached()
    {
        var calls = 0;
        var (client, _) = CreateClient(_ => ++calls == 1
            ? StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError)
            : StubHttpHandler.Json(Table));

        // 5xx 是故障而不是“没有该合约”，必须抛出，且不能把失败缓存成空表
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetPerpAsync("BTC"));
        var recovered = await client.GetPerpAsync("BTC");

        Assert.IsNotNull(recovered);
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_ReadsSettledHourlyRatesAndPostsContractNameWithStartTime()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json("""
            [{"coin":"kPEPE","fundingRate":"-0.0000112192","premium":"-0.0005897534","time":1795345200049},
             {"coin":"kPEPE","fundingRate":"0.0000125","premium":"0.0001","time":1795348800021}]
            """));
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1_795_345_000_000);

        var records = await client.GetFundingHistoryAsync("kPEPE", start);

        Assert.AreEqual(new HyperliquidFundingRecord(-0.0000112192m, 1795345200049), records[0]);
        Assert.AreEqual(new HyperliquidFundingRecord(0.0000125m, 1795348800021), records[1]);
        Assert.AreEqual("""{"type":"fundingHistory","coin":"kPEPE","startTime":1795345000000}""", handler.RequestBodies.Single());
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_ShouldAcceptScientificNotationSoATinyRateDoesNotFailTheWholeRead()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json("""
            [{"coin":"BTC","fundingRate":"1.2E-7","premium":"0","time":1795345200049},
             {"coin":"BTC","fundingRate":"-5e-8","premium":"0","time":1795348800021}]
            """));

        var records = await client.GetFundingHistoryAsync("BTC", DateTimeOffset.FromUnixTimeMilliseconds(1_795_345_000_000));

        Assert.AreEqual(0.00000012m, records[0].FundingRate);
        Assert.AreEqual(-0.00000005m, records[1].FundingRate);
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_UnknownContract_ServerErrorPropagates()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetFundingHistoryAsync("NOPE", DateTimeOffset.UtcNow));
    }
}
