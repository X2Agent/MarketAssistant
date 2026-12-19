using System.Net;
using System.Web;
using MarketAssistant.DataProviders.Derivatives;
using Microsoft.Extensions.Caching.Memory;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// OkxClient 消息层单元测试（桩 HttpMessageHandler，不访问真实网络）。
/// 夹具取自 /api/v5 的真实响应形态：<c>{"code":"0","msg":"","data":[...]}</c>，
/// 错误同样是 HTTP 200 但 <c>code</c> 非 "0"，合约不存在是 <c>51001</c>。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class OkxClientTest
{
    private const string Instruments = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","state":"live","ctVal":"0.01","ctValCcy":"BTC","ctMult":"1","lotSz":"0.01","tickSz":"0.1"},
          {"instId":"PEPE-USDT-SWAP","state":"live","ctVal":"10000000","ctValCcy":"PEPE","ctMult":"1"},
          {"instId":"OLD-USDT-SWAP","state":"suspend","ctVal":"1","ctValCcy":"OLD","ctMult":"1"}]}
        """;

    /// <summary><c>instType=SWAP</c> 的批量接口同时返回币本位（-USD-SWAP）、USDC 本位与 USDT 本位合约。</summary>
    private const string MixedMarginContracts = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USD-SWAP","state":"live","ctVal":"100","ctValCcy":"USD","ctMult":"1","lotSz":"1","oiUsd":"9000000000","ts":"1796143771411"},
          {"instId":"BTC-USDC-SWAP","state":"live","ctVal":"0.0001","ctValCcy":"BTC","ctMult":"1","lotSz":"1","oiUsd":"500000000","ts":"1796143771411"},
          {"instId":"BTC-USDT-SWAP","state":"live","ctVal":"0.01","ctValCcy":"BTC","ctMult":"1","lotSz":"0.01","oiUsd":"2087348904.94","ts":"1796143771411"}]}
        """;

    private const string OpenInterest = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","oi":"36237.2","oiCcy":"35.7","oiUsd":"2087348904.94","ts":"1796143771411"},
          {"instId":"PEPE-USDT-SWAP","oi":"123","oiCcy":"1000000","oiUsd":"40859591.10","ts":"1796143771411"}]}
        """;

    private const string MarkPrices = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","instType":"SWAP","markPx":"58558.5","ts":"1796143771411"},
          {"instId":"PEPE-USDT-SWAP","instType":"SWAP","markPx":"0.0032983","ts":"1796143771411"}]}
        """;

    private const string FundingRateBtc = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","fundingRate":"-0.00002598","fundingTime":"1795948800000","nextFundingTime":"1795977600000","settFundingRate":"-0.00001234"}]}
        """;

    private const string FundingHistoryBtc = """
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","fundingRate":"0.0000664510","fundingTime":"1796112000000"},
          {"instId":"BTC-USDT-SWAP","fundingRate":"-0.0000053100","fundingTime":"1796083200000"}]}
        """;

    private const string InstrumentNotFound = """{"code":"51001","msg":"Instrument ID does not exist","data":[]}""";

    private const string RateLimited = """{"code":"50011","msg":"Too many requests","data":[]}""";

    private static (OkxClient Client, StubHttpHandler Handler) CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpHandler(responder);
        var factory = handler.CreateFactory(_ => new Uri("https://www.okx.com/"));
        return (new OkxClient(factory), handler);
    }

    private static string Query(HttpRequestMessage request, string key) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)[key] ?? string.Empty;

    [TestMethod]
    public async Task GetSwapInstrumentsAsync_ReadsContractSpecs()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(Instruments));

        var instruments = await client.GetSwapInstrumentsAsync();

        Assert.HasCount(3, instruments);
        var btc = instruments.Single(item => item.InstrumentId == "BTC-USDT-SWAP");
        Assert.AreEqual(0.01m, btc.ContractValue);
        Assert.AreEqual(0.01m, btc.LotSize, "下单步长（单位：张）：OKX 下单的 sz 必须是它的整数倍");
        Assert.AreEqual(0.1m, btc.TickSize, "价格步长：限价与条件单触发价必须是它的整数倍");
        Assert.AreEqual("BTC", btc.ContractValueCurrency);
        Assert.AreEqual("live", btc.State);
        Assert.AreEqual("https://www.okx.com/api/v5/public/instruments?instType=SWAP", handler.RequestUrls.Single());
    }

    [TestMethod]
    public async Task GetSwapInstrumentsAsync_ShouldKeepOnlyUsdtMarginedContracts()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(MixedMarginContracts));

        var instruments = await client.GetSwapInstrumentsAsync();

        Assert.AreEqual("BTC-USDT-SWAP", Assert.ContainsSingle(instruments).InstrumentId, "币本位与 USDC 本位的面值口径不同，不能混进规格表");
    }

    [TestMethod]
    public async Task GetOpenInterestAsync_ShouldKeepOnlyUsdtMarginedContractsSoTheCoinMarginedBookDoesNotInflateTheCoin()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(MixedMarginContracts));

        var openInterest = await client.GetOpenInterestAsync();

        var btc = Assert.ContainsSingle(openInterest);
        Assert.AreEqual("BTC-USDT-SWAP", btc.InstrumentId);
        Assert.AreEqual(2087348904.94m, btc.OpenInterestUsd, "按币种取持仓量时，币本位那份（90 亿）不能顶掉 USDT 本位的");
    }

    [TestMethod]
    public async Task GetOpenInterestAsync_ReturnsUsdNotional()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(OpenInterest));

        var openInterest = await client.GetOpenInterestAsync();

        var btc = openInterest.Single(item => item.InstrumentId == "BTC-USDT-SWAP");
        Assert.AreEqual(2087348904.94m, btc.OpenInterestUsd, "必须是 oiUsd（单边名义美元），不是合约张数 oi");
    }

    [TestMethod]
    public async Task GetMarkPricesAsync_ReturnsPerContractMarkPrice()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(MarkPrices));

        var prices = await client.GetMarkPricesAsync();

        Assert.AreEqual(58558.5m, prices.Single(item => item.InstrumentId == "BTC-USDT-SWAP").MarkPrice);
        Assert.AreEqual(0.0032983m, prices.Single(item => item.InstrumentId == "PEPE-USDT-SWAP").MarkPrice);
    }

    [TestMethod]
    public async Task GetFundingRateAsync_ReadsCurrentRateAndSettlementWindow()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(FundingRateBtc));

        var funding = await client.GetFundingRateAsync("BTC-USDT-SWAP");

        Assert.AreEqual(-0.00002598m, funding!.FundingRate);
        Assert.AreEqual("1795948800000", funding.FundingTime);
        Assert.AreEqual("1795977600000", funding.NextFundingTime);
        Assert.AreEqual("-0.00001234", funding.SettledFundingRate);
        Assert.Contains("instId=BTC-USDT-SWAP", handler.RequestUrls.Single(), "费率接口只接受单个 instId，不能批量");
    }

    [TestMethod]
    public async Task GetFundingRateAsync_MissingInstrument_ReturnsNullNotAnError()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(InstrumentNotFound));

        Assert.IsNull(await client.GetFundingRateAsync("NOPE-USDT-SWAP"), "51001 表示没有该合约，不能与故障混淆");
    }

    [TestMethod]
    public async Task GetFundingRateAsync_OtherErrorCode_Throws()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(RateLimited));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.GetFundingRateAsync("BTC-USDT-SWAP"));

        Assert.Contains("50011", exception.Message);
    }

    [TestMethod]
    public async Task GetFundingRateAsync_HttpError_Propagates()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetFundingRateAsync("BTC-USDT-SWAP"));
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_ReadsSettledRatesWithLimit()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(FundingHistoryBtc));

        var records = await client.GetFundingHistoryAsync("BTC-USDT-SWAP");

        Assert.HasCount(2, records);
        Assert.AreEqual(0.0000664510m, records[0].FundingRate);
        Assert.AreEqual("1796112000000", records[0].FundingTime);
        var url = handler.RequestUrls.Single(u => u.Contains("/funding-rate-history"));
        Assert.Contains("instId=BTC-USDT-SWAP", url);
        Assert.Contains("limit=100", url);
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_ErrorCode_Throws()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(RateLimited));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.GetFundingHistoryAsync("BTC-USDT-SWAP"));
    }

    private const long HourlyNewest = 1_796_803_200_000;

    private const long OneHour = 3_600_000;

    /// <summary>1 小时结算的合约：从 <paramref name="newest"/> 起每小时一条、新到旧，<paramref name="count"/> 条。</summary>
    private static string HourlyHistory(long newest, int count)
    {
        var rows = Enumerable.Range(0, count).Select(index =>
            $$$"""{"instId":"X-USDT-SWAP","fundingRate":"0.00001","fundingTime":"{{{newest - index * OneHour}}}"}""");
        return $$$"""{"code":"0","msg":"","data":[{{{string.Join(",", rows)}}}]}""";
    }

    /// <summary>按 <c>after</c> 游标分页的桩：没有 after 返回最新一页，之后每页返回比游标更早的 100 条；总共 <paramref name="available"/> 条。</summary>
    private static (OkxClient Client, StubHttpHandler Handler) CreatePagedHistory(int available) =>
        CreateClient(request =>
        {
            var after = Query(request, "after");
            var newest = after.Length == 0 ? HourlyNewest : long.Parse(after) - OneHour;
            var served = (HourlyNewest - newest) / OneHour;
            return StubHttpHandler.Json(HourlyHistory(newest, (int)Math.Min(100, available - served)));
        });

    [TestMethod]
    public async Task GetFundingHistorySinceAsync_ShouldPageBackWithAfterUntilTheWindowStartIsCovered()
    {
        // 1 小时结算：100 条只覆盖约 4 天，7 天窗口（168 条）需要两页
        var (client, handler) = CreatePagedHistory(available: 300);
        var since = DateTimeOffset.FromUnixTimeMilliseconds(HourlyNewest - 167 * OneHour);

        var records = await client.GetFundingHistorySinceAsync("X-USDT-SWAP", since);

        Assert.HasCount(200, records, "第二页的最老一条（−199 小时）已翻过窗口起点（−167 小时），不再翻第三页");
        Assert.AreEqual(200, records.Select(record => record.FundingTime).Distinct().Count(), "翻页不重复也不遗漏");
        Assert.AreEqual(2, handler.RequestUrls.Count);
        Assert.DoesNotContain("after=", handler.RequestUrls[0]);
        Assert.Contains($"after={HourlyNewest - 99 * OneHour}", handler.RequestUrls[1], "游标是上一页最老一条的结算时刻");
        Assert.IsTrue(handler.RequestUrls.All(url => url.Contains("limit=100")));
    }

    [TestMethod]
    public async Task GetFundingHistorySinceAsync_WhenTheFirstPageAlreadyCoversTheStart_ShouldNotRequestAgain()
    {
        var (client, handler) = CreatePagedHistory(available: 300);
        var since = DateTimeOffset.FromUnixTimeMilliseconds(HourlyNewest - 50 * OneHour);

        var records = await client.GetFundingHistorySinceAsync("X-USDT-SWAP", since);

        Assert.HasCount(100, records);
        Assert.HasCount(1, handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetFundingHistorySinceAsync_WhenTheHistoryIsShorterThanTheWindow_ShouldStopAtTheOldestRecord()
    {
        // 历史只有 130 条（保留期之外取不到）：翻到不足一页就停，返回里最早一条晚于 since，由调用方识别数据不全
        var (client, handler) = CreatePagedHistory(available: 130);
        var since = DateTimeOffset.FromUnixTimeMilliseconds(HourlyNewest - 400 * OneHour);

        var records = await client.GetFundingHistorySinceAsync("X-USDT-SWAP", since);

        Assert.HasCount(130, records);
        Assert.HasCount(2, handler.RequestUrls);
        Assert.IsGreaterThan(since.ToUnixTimeMilliseconds(), records.Min(record => long.Parse(record.FundingTime)));
    }

    [TestMethod]
    public async Task GetFundingHistorySinceAsync_ErrorOnALaterPage_Throws()
    {
        var requests = 0;
        var (client, _) = CreateClient(request => ++requests == 1
            ? StubHttpHandler.Json(HourlyHistory(HourlyNewest, 100))
            : StubHttpHandler.Json(RateLimited));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.GetFundingHistorySinceAsync("X-USDT-SWAP", DateTimeOffset.FromUnixTimeMilliseconds(HourlyNewest - 400 * OneHour)));
    }

    [TestMethod]
    public async Task BulkEndpoints_NeverSendInstId()
    {
        // 批量端点必须只带 instType，带上 instId 会被 OKX 当成非法组合
        var (client, handler) = CreateClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v5/public/instruments" => StubHttpHandler.Json(Instruments),
            "/api/v5/public/open-interest" => StubHttpHandler.Json(OpenInterest),
            _ => StubHttpHandler.Json(MarkPrices)
        });

        await client.GetSwapInstrumentsAsync();
        await client.GetOpenInterestAsync();
        await client.GetMarkPricesAsync();

        Assert.IsTrue(handler.RequestUrls.All(url => !url.Contains("instId=")), "批量端点不应带 instId");
        Assert.IsTrue(handler.RequestUrls.All(url => Query(new HttpRequestMessage(HttpMethod.Get, url), "instType") == "SWAP"));
    }
}
