using System.Globalization;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading.Exchanges;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// 各场所的资金费流水（<see cref="MarketAssistant.Trading.Abstractions.IFundingIncomeSource"/>）：
/// 统一成「结算时间 + 收取为正的 USDT 金额」，对冲组据此按腿累加资金费，记账代码不认识场所。
/// 三个场所的来源差别很大——币安是收益流水、OKX 是账单（最新的在前、要翻页）、Hyperliquid 是整个账户的资金费历史（要按币种筛）。
/// </summary>
[TestClass]
public sealed class FundingIncomeSourceTest
{
    private static BinanceFuturesExchangeClient BinanceClient(StubHttpHandler http)
    {
        var auth = new Mock<IBinanceAuthService>();
        auth.Setup(service => service.SignQueryStringAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string query, CancellationToken _) => query + "&signature=test");
        var account = new BinanceFuturesAccountService(
            http.CreateFactory(_ => new Uri("https://fapi.binance.test")),
            NullLogger<BinanceFuturesAccountService>.Instance, auth.Object, "binance-income-" + Guid.NewGuid().ToString("N"), "币安合约");
        return new BinanceFuturesExchangeClient(account, "Binance");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_ShouldQueryFundingFeeIncomeFromTheStartTimeAndKeepTheSigns()
    {
        var http = new StubHttpHandler(_ => StubHttpHandler.Json(
            """
            [{"symbol":"BTCUSDT","incomeType":"FUNDING_FEE","income":"-0.37500000","asset":"USDT","time":1700000000000,"tranId":1},
             {"symbol":"BTCUSDT","incomeType":"FUNDING_FEE","income":"0.12000000","asset":"USDT","time":1700028800000,"tranId":2}]
            """));
        var client = BinanceClient(http);
        var since = DateTimeOffset.FromUnixTimeMilliseconds(1_699_990_000_000);

        var payments = await client.GetFundingIncomeAsync("BTCUSDT", since, default);

        Assert.HasCount(2, payments);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), payments[0].SettledAt);
        Assert.AreEqual(-0.375m, payments[0].AmountUsd, "支付为负");
        Assert.AreEqual(0.12m, payments[1].AmountUsd, "收取为正");
        var url = http.RequestUrls.Single();
        StringAssert.Contains(url, "/fapi/v1/income?");
        StringAssert.Contains(url, "symbol=BTCUSDT");
        StringAssert.Contains(url, "incomeType=FUNDING_FEE");
        StringAssert.Contains(url, "startTime=1699990000000");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_WhenTheRequestFails_ShouldThrowInsteadOfReturningAnEmptyLedger()
    {
        var http = new StubHttpHandler(_ => StubHttpHandler.Json("""{"code":-1021,"msg":"Timestamp outside recvWindow"}""", System.Net.HttpStatusCode.BadRequest));
        var client = BinanceClient(http);

        await Assert.ThrowsAsync<FriendlyException>(() => client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddDays(-1), default));
    }

    /// <summary>构造一条 OKX 资金费账单；ts 以毫秒时间戳表示。</summary>
    private static string Bill(int id, string instrumentId = "BTC-USDT-SWAP", string change = "0.01") =>
        $$"""{"billId":"{{id}}","instId":"{{instrumentId}}","ts":"{{1_700_000_000_000 + id * 1000L}}","balChg":"{{change}}","type":"8"}""";

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_ShouldPageThroughEveryBillAndKeepOnlyTheLegsContractOldestFirst()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/bills", request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            // 第一页满 100 条（最新的在前，其中混着一条 ETH 的账单），之后每次带 after=上一页最后一条的 billId
            return query["after"] switch
            {
                null => OkxTestHost.Data([.. Enumerable.Range(101, 100).Reverse()
                    .Select(id => id == 150 ? Bill(id, "ETH-USDT-SWAP") : Bill(id))]),
                "101" => OkxTestHost.Data(Bill(100, change: "-0.03"), Bill(99), Bill(98, "ETH-USDT-SWAP")),
                var other => throw new InvalidOperationException($"unexpected after={other}")
            };
        });
        var since = DateTimeOffset.UtcNow.AddHours(-12);

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", since, default);

        Assert.HasCount(101, payments, "第一页 99 条 BTC（一条 ETH 被筛掉）+ 第二页 2 条 BTC（一条 ETH 被筛掉）");
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000 + 99_000), payments[0].SettledAt, "按时间升序，最旧的在前");
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000 + 200_000), payments[^1].SettledAt);
        Assert.AreEqual(-0.03m, payments[1].AmountUsd, "balChg 带符号：负为支付");
        Assert.AreEqual(2, host.CountOf("GET", "/api/v5/account/bills"));
        var first = host.Calls.First(call => call.Path == "/api/v5/account/bills").PathAndQuery;
        StringAssert.Contains(first, "instType=SWAP");
        StringAssert.Contains(first, "type=8");
        StringAssert.Contains(first, "begin=" + since.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_ForAStartOlderThanTheRecentWindow_ShouldReadTheArchiveEndpoint()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/bills-archive", OkxTestHost.Data(Bill(1)));

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddDays(-30), default);

        Assert.HasCount(1, payments);
        Assert.AreEqual(0, host.CountOf("GET", "/api/v5/account/bills"), "最近 7 天之外的账单只在归档接口里");
        Assert.AreEqual(1, host.CountOf("GET", "/api/v5/account/bills-archive"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_WhenThereAreNoBills_ShouldReturnAnEmptyListNotAFailure()
    {
        var host = new OkxTestHost();

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddHours(-3), default);

        Assert.IsEmpty(payments);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_WhenTheExchangeRejectsTheRequest_ShouldThrow()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/bills", """{"code":"50011","msg":"Request too frequent","data":[]}""");

        await Assert.ThrowsAsync<FriendlyException>(() => host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddHours(-3), default));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_ShouldFilterTheAccountFundingHistoryByTheLegsCoin()
    {
        using var host = new HyperliquidTestHost();
        host.On(
            "info:userFunding",
            """
            [{"time":1700000000000,"hash":"0x00","delta":{"type":"funding","coin":"BTC","usdc":"0.25","szi":"-0.01","fundingRate":"0.0000125"}},
             {"time":1700003600000,"hash":"0x00","delta":{"type":"funding","coin":"ETH","usdc":"-0.1","szi":"1","fundingRate":"0.00001"}},
             {"time":1700007200000,"hash":"0x00","delta":{"type":"funding","coin":"BTC","usdc":"-0.05","szi":"-0.01","fundingRate":"-0.000004"}}]
            """);
        var since = DateTimeOffset.FromUnixTimeMilliseconds(1_699_999_000_000);

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", since, default);

        Assert.HasCount(2, payments, "整个账户的资金费历史里只有 BTC 的两笔属于这条腿");
        Assert.AreEqual(0.25m, payments[0].AmountUsd);
        Assert.AreEqual(-0.05m, payments[1].AmountUsd);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), payments[0].SettledAt);
        var request = host.Single("info:userFunding").Json;
        Assert.AreEqual(1_699_999_000_000, request.GetProperty("startTime").GetInt64());
        Assert.AreEqual(host.AccountAddress, request.GetProperty("user").GetString(), ignoreCase: true);
    }

    /// <summary>构造一条 Hyperliquid 资金费流水；time 为毫秒时间戳。</summary>
    private static string HyperliquidFunding(long time, string coin, string usdc) =>
        $$$"""{"time":{{{time}}},"hash":"0x00","delta":{"type":"funding","coin":"{{{coin}}}","usdc":"{{{usdc}}}","szi":"-0.01","fundingRate":"0.0000125"}}""";

    /// <summary>满页（500 条）：前 499 条是 ETH，最后一条的币种由 <paramref name="lastCoin"/> 决定；每条相隔 1 秒。</summary>
    private static string HyperliquidFullPage(long start, string lastCoin) =>
        HyperliquidTestHost.ArrayOf(
        [
            .. Enumerable.Range(0, 499).Select(index => HyperliquidFunding(start + index * 1000L, "ETH", "-0.1")),
            HyperliquidFunding(start + 499_000L, lastCoin, "0.25")
        ]);

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_WhenOtherCoinsFillTheFirstPage_ShouldKeepPagingUntilTheLegsEntriesAppear()
    {
        // 流水含账户全部币种、单页 500 条：只取首页的话，别的币种占满首页时这条腿的资金费永远取不到，水位也推不动
        const long start = 1_700_000_000_000;
        using var host = new HyperliquidTestHost();
        host.On("info:userFunding", call => call.Json.GetProperty("startTime").GetInt64() == start
            ? HyperliquidFullPage(start, "ETH")
            : HyperliquidTestHost.ArrayOf(
                HyperliquidFunding(start + 499_000L, "ETH", "-0.1"),
                HyperliquidFunding(start + 500_000L, "BTC", "0.25"),
                HyperliquidFunding(start + 3_600_000L, "BTC", "-0.05")));

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.FromUnixTimeMilliseconds(start), default);

        Assert.HasCount(2, payments);
        Assert.AreEqual(0.25m, payments[0].AmountUsd);
        Assert.AreEqual(-0.05m, payments[1].AmountUsd);
        Assert.AreEqual(2, host.CountOf("info:userFunding"), "首页满 500 条说明后面还有，第二页不满即取完");
        var secondRequest = host.Calls.Last(call => call.Route == "info:userFunding").Json;
        Assert.AreEqual(start + 499_000L, secondRequest.GetProperty("startTime").GetInt64(), "下一页从上一页最后一条的时间（含）起，不能 +1 漏掉同一时刻的其他币种");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_WhenAPageBoundaryEntryIsReturnedTwice_ShouldCountItOnce()
    {
        const long start = 1_700_000_000_000;
        using var host = new HyperliquidTestHost();
        host.On("info:userFunding", call => call.Json.GetProperty("startTime").GetInt64() == start
            ? HyperliquidFullPage(start, "BTC")
            : HyperliquidTestHost.ArrayOf(HyperliquidFunding(start + 499_000L, "BTC", "0.25")));

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.FromUnixTimeMilliseconds(start), default);

        Assert.HasCount(1, payments, "边界那一条在两页里各出现一次，按结算时间去重，不能记两次资金费");
        Assert.AreEqual(0.25m, payments[0].AmountUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_ShouldAcceptScientificNotationIncome()
    {
        var http = new StubHttpHandler(_ => StubHttpHandler.Json(
            """[{"symbol":"BTCUSDT","incomeType":"FUNDING_FEE","income":"-1.5E-7","asset":"USDT","time":1700000000000,"tranId":1}]"""));

        var payments = await BinanceClient(http).GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.FromUnixTimeMilliseconds(1_699_990_000_000), default);

        Assert.AreEqual(-0.00000015m, payments.Single().AmountUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_WithoutCredentials_ShouldThrowInsteadOfReturningAnEmptyLedger()
    {
        using var host = new HyperliquidTestHost(credentialsConfigured: false);

        await Assert.ThrowsAsync<FriendlyException>(() => host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddHours(-3), default));
    }
}
