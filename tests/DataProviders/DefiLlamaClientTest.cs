using System.Net;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Caching.Memory;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// DefiLlamaClient 消息层单元测试（桩 HttpMessageHandler，不访问真实网络）。
/// 夹具取自 DefiLlama 真实响应的字段形态。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class DefiLlamaClientTest
{
    private static DefiLlamaClient CreateClient(StubHttpHandler handler) =>
        new(handler.CreateFactory(_ => new Uri("https://api.llama.fi/")), new MemoryCache(new MemoryCacheOptions()));

    [TestMethod]
    public async Task GetProtocolsAsync_DeserializesDirectoryShapeAndIgnoresUnreadFields()
    {
        const string json = """
            [
              {"id":"182","name":"Lido","symbol":"LDO","category":"Liquid Staking","slug":"lido",
               "tvl":15978019535.2059,"change_1d":-0.5178,"change_7d":-1.4989,"mcap":190621118.015,"gecko_id":"lido-dao",
               "chains":["Ethereum","Solana"],"chainTvls":{"Ethereum":{"tvl":[]}},"tokenBreakdowns":{}},
              {"name":"Aave V3","symbol":"AAVE","category":"Lending","slug":"aave-v3","parentProtocol":"parent#aave",
               "tvl":15252573147.4562,"change_1d":-0.3189,"change_7d":1.9573,"mcap":null,"gecko_id":null,"chains":["Ethereum","Base"]},
              {"name":"Dead Fork","symbol":"-","slug":"dead-fork","tvl":null,"change_1d":-100,"chains":[]}
            ]
            """;
        var client = CreateClient(new StubHttpHandler(_ => StubHttpHandler.Json(json)));

        var protocols = await client.GetProtocolsAsync();

        Assert.HasCount(3, protocols);
        Assert.AreEqual("lido", protocols[0].Slug);
        Assert.AreEqual(15978019535.2059m, protocols[0].Tvl);
        Assert.AreEqual("lido-dao", protocols[0].GeckoId);
        Assert.AreEqual("parent#aave", protocols[1].ParentProtocol);
        Assert.IsNull(protocols[1].Mcap, "mcap 为 null 表示 DefiLlama 未提供，不能当作 0");
        Assert.IsNull(protocols[2].Tvl);
        Assert.AreEqual(-100m, protocols[2].Change1d);
    }

    [TestMethod]
    public async Task GetProtocolsAsync_SecondCallWithinCacheWindow_DoesNotHitNetwork()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("[]"));
        var client = CreateClient(handler);

        await client.GetProtocolsAsync();
        await client.GetProtocolsAsync();

        Assert.HasCount(1, handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetProtocolSummaryAsync_BuildsEndpointPerMetricAndAlwaysDropsCharts()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"name":"Uniswap","total24h":929335.97,"total7d":10325431.96,"total30d":57725667.71,"change_1d":-35.59}"""));
        var client = CreateClient(handler);

        var fees = await client.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, "uniswap");
        await client.GetProtocolSummaryAsync(DefiLlamaMetric.Revenue, "uniswap");
        await client.GetProtocolSummaryAsync(DefiLlamaMetric.DexVolume, "uniswap");

        Assert.AreEqual(929335.97m, fees!.Total24h);
        Assert.AreEqual(57725667.71m, fees.Total30d);
        Assert.AreSequenceEqual(
        [
            "https://api.llama.fi/summary/fees/uniswap?excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true",
            "https://api.llama.fi/summary/fees/uniswap?dataType=dailyRevenue&excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true",
            "https://api.llama.fi/summary/dexs/uniswap?excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true"
        ], handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetChainSummaryAsync_UsesOverviewEndpointWithEscapedChainName()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"total24h":774882949.73,"total7d":8217939656.1,"total30d":51545832588.39,"change_1d":-20.62}"""));
        var client = CreateClient(handler);

        var summary = await client.GetChainSummaryAsync(DefiLlamaMetric.DexVolume, "Hyperliquid L1");

        Assert.AreEqual(-20.62m, summary!.Change1d);
        Assert.AreEqual(
            "https://api.llama.fi/overview/dexs/Hyperliquid%20L1?excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true",
            handler.RequestUrls.Single());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.NotFound)]
    public async Task GetProtocolSummaryAsync_UnknownProtocol_ReturnsNullAndIsCached(HttpStatusCode status)
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("{}", status));
        var client = CreateClient(handler);

        Assert.IsNull(await client.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, "no-such-protocol"));
        Assert.IsNull(await client.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, "no-such-protocol"));
        Assert.HasCount(1, handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetProtocolSummaryAsync_ServerError_ThrowsAndIsNotCached()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ => ++calls == 1
            ? StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError)
            : StubHttpHandler.Json("""{"total24h":1}"""));
        var client = CreateClient(handler);

        // 5xx 是故障而不是"没有数据"，必须与 null 区分，且不能把失败缓存成空
        await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => client.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, "uniswap"));
        var recovered = await client.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, "uniswap");

        Assert.AreEqual(1m, recovered!.Total24h);
    }

    [TestMethod]
    public async Task GetProtocolsAsync_NotFoundOnDirectory_IsFailureNotEmpty()
    {
        var client = CreateClient(new StubHttpHandler(_ => StubHttpHandler.Json("{}", HttpStatusCode.NotFound)));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetProtocolsAsync());
    }

    [TestMethod]
    public async Task GetStablecoinsAsync_DeserializesPriceAndSupplySnapshots_UsingAbsoluteHost()
    {
        const string json = """
            {"peggedAssets":[
              {"name":"Tether","symbol":"USDT","pegType":"peggedUSD","pegMechanism":"fiat-backed","price":0.99910504,
               "circulating":{"peggedUSD":173511589646.5193},"circulatingPrevDay":{"peggedUSD":173711410655.94412},
               "circulatingPrevWeek":{"peggedUSD":174656583470.1688},"circulatingPrevMonth":{"peggedUSD":180327366762.5821},
               "chainCirculating":{}},
              {"name":"Euro Coin","symbol":"EURC","pegType":"peggedEUR","pegMechanism":"fiat-backed","price":null,
               "circulating":{"peggedEUR":300000000}}
            ]}
            """;
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(json));
        var client = CreateClient(handler);

        var coins = await client.GetStablecoinsAsync();

        Assert.HasCount(2, coins);
        Assert.AreEqual(0.99910504m, coins[0].Price);
        Assert.AreEqual(173511589646.5193m, coins[0].Circulating!.PeggedUsd);
        Assert.AreEqual(180327366762.5821m, coins[0].CirculatingPrevMonth!.PeggedUsd);
        Assert.IsNull(coins[1].Price, "无价格的稳定币必须保持 null，不能当作 0 或 1");
        Assert.IsNull(coins[1].Circulating!.PeggedUsd, "非美元稳定币的流通量不在 peggedUSD 字段");
        Assert.AreEqual("https://stablecoins.llama.fi/stablecoins?includePrices=true", handler.RequestUrls.Single());
    }
}
