using System.Net;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// OKX 适配器的下单安全面：价格与数量的取整 / 下限、「结果未知」与「明确被拒」的异常形状、
/// post_only 被系统撤销的映射，以及只处理 USDT 本位永续、资金费账单的取值。
/// 这些点写错的共同后果是静默的：价格精度不对被拒、把已落地的订单当成被拒而脱离跟踪、
/// 把从未发出的订单当成结果未知而冻结交易对、把手动开的币本位持仓当成币数记账。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class OkxOrderSafetyTest
{
    private const string OrderPath = "/api/v5/trade/order";
    private const string AlgoPath = "/api/v5/trade/order-algo";

    private static string Accepted(string orderId = "7001", string clientOrderId = "MA1") =>
        OkxTestHost.Data($$"""{"ordId":"{{orderId}}","clOrdId":"{{clientOrderId}}","sCode":"0","sMsg":""}""");

    // ---------- 价格步长与最小下单量 ----------

    [TestMethod]
    [DataRow("59000.04", "59000", DisplayName = "不足半个步长向下取到整步")]
    [DataRow("59000.06", "59000.1", DisplayName = "超过半个步长向上取整")]
    [DataRow("59000.1", "59000.1", DisplayName = "已是步长整数倍则不变")]
    public async Task PlaceOrder_LimitPrice_ShouldBeRoundedToTheTickSize(string price, string expectedPrice)
    {
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "live", "100", "0", orderType: "limit", price: expectedPrice)));

        await host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Limit, 1m, decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture), "MA1");

        var sentPrice = host.Single("POST", OrderPath).Json.GetProperty("px").GetString();
        Assert.AreEqual(
            decimal.Parse(expectedPrice, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(sentPrice!, System.Globalization.CultureInfo.InvariantCulture),
            "价格必须是 tickSz 的整数倍，否则交易所会拒单");
    }

    [TestMethod]
    public async Task PlaceOrder_ConditionTriggerPrice_ShouldBeRoundedToTheTickSize()
    {
        var host = new OkxTestHost();
        host.On("POST", AlgoPath, OkxTestHost.Data("""{"algoId":"590","algoClOrdId":"MC1S","sCode":"0","sMsg":""}"""));
        host.On("GET", AlgoPath, OkxTestHost.Data(OkxTestHost.AlgoJson("590", "live", "100", stopLoss: "58000")));

        await host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.StopMarket, 1m, clientOrderId: "MC1S", reduceOnly: true, stopPrice: 57999.96m);

        var triggerPrice = host.Single("POST", AlgoPath).Json.GetProperty("slTriggerPx").GetString();
        Assert.AreEqual(58000m, decimal.Parse(triggerPrice!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task PlaceOrder_WhenTheSpecHasNoTickSize_ShouldKeepThePriceAsGiven()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/public/instruments", OkxTestHost.Data(
            """{"instId":"BTC-USDT-SWAP","state":"live","ctVal":"0.01","ctValCcy":"BTC","ctMult":"1","lotSz":"0.01","minSz":"0.1"}"""));
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "live", "100", "0", orderType: "limit", price: "59000.04")));

        await host.Client.PlaceOrderAsync("BTCUSDT", OrderSide.Buy, OrderType.Limit, 1m, 59000.04m, "MA1");

        Assert.AreEqual("59000.04", host.Single("POST", OrderPath).Json.GetProperty("px").GetString(), "规格里没有步长就不能猜一个来改价格");
    }

    [TestMethod]
    public async Task PlaceOrder_OpeningBelowTheMinimumSize_ShouldBeRejectedLocally()
    {
        // BTC 的 minSz 是 0.1 张；0.0005 币 = 0.05 张，是步长（0.01 张）的整数倍但低于最小下单量
        var host = new OkxTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.0005m));

        StringAssert.Contains(exception.Message, "最小下单量");
        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("POST", OrderPath), "低于 minSz 的单不发出去，也不留给交易所报晦涩的错");
    }

    [TestMethod]
    public async Task PlaceOrder_ReduceOnlyBelowTheMinimumSize_ShouldStillBeSentSoAResidualCanBeClosed()
    {
        // 减少敞口的动作不能被最小下单量挡住：残余持仓只要不小于一个步长就必须能平
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "filled", "5", "5", side: "sell", averagePrice: "60000")));

        await host.Client.PlaceOrderAsync("BTCUSDT", OrderSide.Sell, OrderType.Market, 0.0005m, clientOrderId: "MA1", reduceOnly: true);

        Assert.AreEqual("0.05", host.Single("POST", OrderPath).Json.GetProperty("sz").GetString());
    }

    // ---------- 结果未知 vs 明确被拒 ----------

    [TestMethod]
    [DataRow("50004", DisplayName = "接口超时：OKX 明说不代表请求失败")]
    [DataRow("50013", DisplayName = "系统繁忙")]
    [DataRow("50026", DisplayName = "系统错误")]
    public async Task PlaceOrder_OutcomeUnknownCodeInTheBody_ShouldBeATransportFailureSoTheCallerChecksTheOrder(string code)
    {
        var host = new OkxTestHost();
        host.On("POST", OrderPath, $$"""{"code":"{{code}}","msg":"unknown outcome","data":[]}""");

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        StringAssert.Contains(exception.Message, code);
    }

    [TestMethod]
    [DataRow("50004")]
    [DataRow("50013")]
    [DataRow("50026")]
    public async Task PlaceOrder_OutcomeUnknownCodeOnTheItem_ShouldBeATransportFailure(string code)
    {
        // 外层 code 为 "0"，逐单 sCode 说明结果未知
        var host = new OkxTestHost();
        host.On("POST", OrderPath, OkxTestHost.Data($$"""{"ordId":"","clOrdId":"MA1","sCode":"{{code}}","sMsg":"unknown outcome"}"""));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m, clientOrderId: "MA1"));
    }

    [TestMethod]
    public async Task PlaceOrder_OutcomeUnknownCodeBehindANonSuccessStatus_ShouldBeATransportFailure()
    {
        var host = new OkxTestHost();
        host.On("POST", OrderPath, """{"code":"50004","msg":"Endpoint request timeout","data":[]}""", HttpStatusCode.BadRequest);

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        Assert.AreEqual(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [TestMethod]
    public async Task PlaceOrder_RateLimited_ShouldRemainADefiniteRejection()
    {
        // 限频（50011）是请求没被处理的明确拒绝，不能和「结果未知」混为一谈而冻结交易对
        var host = new OkxTestHost();
        host.On("POST", OrderPath, """{"code":"50011","msg":"Too many requests","data":[]}""", HttpStatusCode.TooManyRequests);

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    public async Task PlaceOrder_AcceptedButReadbackBusy_ShouldBeATransportFailureNotARejection()
    {
        // 订单已受理，回查时系统繁忙：结果未知，必须能被执行链按客户订单 ID 收敛
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted("1001"));
        host.On("GET", OrderPath, """{"code":"50013","msg":"System is busy","data":[]}""");

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m, clientOrderId: "MA1"));
    }

    // ---------- post_only 被系统撤销 ----------

    [TestMethod]
    public async Task PlaceOrder_PostOnlyCanceledBySystemBecauseItWouldTake_ShouldBePostOnlyWouldTake()
    {
        // OKX 不返回错误码：回执成功，随后订单被撤销，cancelSource=31
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(
            """{"instId":"BTC-USDT-SWAP","ordId":"7001","clOrdId":"MA1","side":"buy","ordType":"post_only","state":"canceled","cancelSource":"31","sz":"100","accFillSz":"0","px":"59000","avgPx":"","fee":"0","feeCcy":"USDT"}"""));

        var exception = await Assert.ThrowsExactlyAsync<PostOnlyWouldTakeException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.PostOnlyLimit, 1m, 59000m, "MA1"));

        Assert.IsNull(exception.InnerException, "无内层异常：执行链据此记 REJECTED 并回退市价");
    }

    [TestMethod]
    public async Task PlaceOrder_PostOnlyThatRestsOnTheBook_ShouldReturnTheLiveOrder()
    {
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "live", "100", "0", orderType: "post_only", price: "59000", clientOrderId: "MA1")));

        var result = await host.Client.PlaceOrderAsync("BTCUSDT", OrderSide.Buy, OrderType.PostOnlyLimit, 1m, 59000m, "MA1");

        Assert.AreEqual("NEW", result.Status);
        Assert.AreEqual("LIMIT_MAKER", result.Type);
    }

    [TestMethod]
    public async Task PlaceOrder_PostOnlyCanceledForAnotherReason_ShouldBeReturnedAsCanceledNotAsWouldTake()
    {
        // cancelSource=1（用户撤销）等其它来源不是「会吃单」，不能触发回退市价
        var host = new OkxTestHost();
        host.On("POST", OrderPath, Accepted());
        host.On("GET", OrderPath, OkxTestHost.Data(
            """{"instId":"BTC-USDT-SWAP","ordId":"7001","clOrdId":"MA1","side":"buy","ordType":"post_only","state":"canceled","cancelSource":"1","sz":"100","accFillSz":"0","px":"59000","avgPx":"","fee":"0","feeCcy":"USDT"}"""));

        var result = await host.Client.PlaceOrderAsync("BTCUSDT", OrderSide.Buy, OrderType.PostOnlyLimit, 1m, 59000m, "MA1");

        Assert.AreEqual("CANCELED", result.Status);
    }

    // ---------- 只处理 USDT 本位永续 ----------

    [TestMethod]
    public async Task GetPositions_ShouldIgnoreCoinMarginedAndUsdcContractsHeldOutsideTheApp()
    {
        // 币本位合约一张是 100 美元、不是 0.01 币：混进来会被当成币数记账，规格表里也没有它们
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/positions", OkxTestHost.Data(
            """{"instId":"BTC-USD-SWAP","posSide":"net","pos":"5","avgPx":"60000","markPx":"59000","upl":"1","lever":"5","mgnMode":"isolated","liqPx":""}""",
            """{"instId":"BTC-USDC-SWAP","posSide":"net","pos":"7","avgPx":"60000","markPx":"59000","upl":"1","lever":"5","mgnMode":"isolated","liqPx":""}""",
            """{"instId":"BTC-USDT-SWAP","posSide":"net","pos":"10","avgPx":"60000","markPx":"59000","upl":"1","lever":"5","mgnMode":"isolated","liqPx":"50000"}"""));

        var positions = await host.Client.GetPositionsAsync();

        var position = Assert.ContainsSingle(positions);
        Assert.AreEqual("BTCUSDT", position.Symbol);
        Assert.AreEqual(0.1m, position.PositionAmt);
    }

    [TestMethod]
    public async Task GetOpenOrders_ShouldIgnoreContractsThatAreNotUsdtMargined()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/trade/orders-pending", OkxTestHost.Data(
            OkxTestHost.OrderJson("BTC-USD-SWAP", "1", "live", "5", "0", orderType: "limit", price: "59000"),
            OkxTestHost.OrderJson("BTC-USDT-SWAP", "2", "live", "100", "0", orderType: "limit", price: "59000")));

        var orders = await host.Client.GetOpenOrdersAsync();

        var order = Assert.ContainsSingle(orders);
        Assert.AreEqual("2", order.OrderId);
    }

    // ---------- 数值解析 ----------

    [TestMethod]
    public async Task GetOrder_NumbersInScientificNotation_ShouldNotBeSilentlyReadAsZero()
    {
        var host = new OkxTestHost();
        host.On("GET", OrderPath, OkxTestHost.Data(
            OkxTestHost.OrderJson("PEPE-USDT-SWAP", "7001", "filled", "1", "1", price: "1E-7", averagePrice: "1.5e-7")));

        var result = await host.Client.GetOrderAsync("PEPEUSDT", "7001");

        Assert.AreEqual(0.0000001m, result.Price);
        Assert.AreEqual(0.00000015m, result.AveragePrice);
    }

    // ---------- 资金费账单 ----------

    private static string FundingBill(string accountChange, string positionChange) =>
        $$"""{"billId":"1","instId":"BTC-USDT-SWAP","ts":"1700000000000","balChg":"{{accountChange}}","posBalChg":"{{positionChange}}","type":"8"}""";

    [TestMethod]
    [DataRow("0.01", "0", "0.01", DisplayName = "账户层有变动：取 balChg")]
    [DataRow("-0.02", "-0.02", "-0.02", DisplayName = "两层都有且一致：不重复计")]
    [DataRow("0", "-0.05", "-0.05", DisplayName = "账户层为 0：逐仓资金费取持仓层 posBalChg")]
    [DataRow("", "0.03", "0.03", DisplayName = "账户层字段为空：取 posBalChg")]
    [DataRow("0", "0", "0", DisplayName = "两层都没有变动：就是 0")]
    public async Task Okx_FundingAmount_ShouldPreferTheAccountLevelChangeAndFallBackToThePositionLevel(
        string accountChange, string positionChange, string expected)
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/bills", OkxTestHost.Data(FundingBill(accountChange, positionChange)));

        var payments = await host.Client.GetFundingIncomeAsync("BTCUSDT", DateTimeOffset.UtcNow.AddHours(-3), default);

        var payment = Assert.ContainsSingle(payments);
        Assert.AreEqual(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), payment.AmountUsd);
    }
}
