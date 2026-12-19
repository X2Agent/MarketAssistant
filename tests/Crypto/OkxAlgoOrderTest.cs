using System.Text.Json;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// OKX 的止损 / 止盈是 <c>order-algo</c> 这一套独立接口，不是常规下单的 <c>ordType</c>：
/// 发到 <c>/trade/order</c> 会被交易所拒绝，保护单永远挂不上。订单 ID 用 <c>-algoId</c>（负数）与常规单区分，
/// 与币安合约 algo 单同一约定，下游的对账、撤单、保护单巡检按 ID 符号分流，无需知道交易所差异。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class OkxAlgoOrderTest
{
    private const string AlgoId = "590919993110396111";
    private const string PlaceAlgoPath = "/api/v5/trade/order-algo";
    private const string CancelAlgosPath = "/api/v5/trade/cancel-algos";
    private const string OrderPath = "/api/v5/trade/order";

    // ---------- 请求体 ----------

    [TestMethod]
    public void BuildAlgoOrderBody_StopLoss_ShouldUseTheSlLegTriggeredByMarkPriceAndFilledAtMarket()
    {
        var body = OkxAccountService.BuildAlgoOrderBody(
            "BTC-USDT-SWAP", OrderSide.Sell, OrderType.StopMarket, 1.23m, 58000m, "MC1S", reduceOnly: true);

        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.AreEqual("conditional", json.GetProperty("ordType").GetString());
        Assert.AreEqual("58000", json.GetProperty("slTriggerPx").GetString());
        Assert.AreEqual("mark", json.GetProperty("slTriggerPxType").GetString(), "按标记价触发，不被单笔异常成交价误触发");
        Assert.AreEqual("-1", json.GetProperty("slOrdPx").GetString(), "触发后市价委托");
        Assert.AreEqual("1.23", json.GetProperty("sz").GetString());
        Assert.AreEqual("sell", json.GetProperty("side").GetString());
        Assert.AreEqual("net", json.GetProperty("posSide").GetString());
        Assert.AreEqual("MC1S", json.GetProperty("algoClOrdId").GetString(), "algo 接口的客户 ID 字段叫 algoClOrdId，不是 clOrdId");
        Assert.AreEqual(JsonValueKind.True, json.GetProperty("reduceOnly").ValueKind, "algo 接口的 reduceOnly 是 JSON 布尔，不是字符串");
        Assert.IsFalse(json.TryGetProperty("tpTriggerPx", out _), "一张 algo 单只带一条腿：同时给两条腿时 OKX 只执行止损");
        Assert.IsFalse(json.TryGetProperty("clOrdId", out _));
    }

    [TestMethod]
    public void BuildAlgoOrderBody_TakeProfit_ShouldUseTheTpLeg()
    {
        var body = OkxAccountService.BuildAlgoOrderBody(
            "BTC-USDT-SWAP", OrderSide.Sell, OrderType.TakeProfitMarket, 1m, 62000m, "MC1T", reduceOnly: true);

        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.AreEqual("62000", json.GetProperty("tpTriggerPx").GetString());
        Assert.AreEqual("mark", json.GetProperty("tpTriggerPxType").GetString());
        Assert.AreEqual("-1", json.GetProperty("tpOrdPx").GetString());
        Assert.IsFalse(json.TryGetProperty("slTriggerPx", out _));
    }

    [TestMethod]
    public void BuildAlgoOrderBody_WithoutATriggerPrice_ShouldBeADefiniteLocalRejection()
    {
        foreach (var stopPrice in new decimal?[] { null, 0m })
        {
            var exception = Assert.ThrowsExactly<FriendlyException>(() => OkxAccountService.BuildAlgoOrderBody(
                "BTC-USDT-SWAP", OrderSide.Sell, OrderType.StopMarket, 1m, stopPrice, null, true));

            Assert.IsNull(exception.InnerException, "订单从未发出：无内层异常才是执行链判定「明确被拒」的依据");
        }
    }

    // ---------- 挂单 ----------

    [TestMethod]
    public async Task PlaceOrder_StopMarket_ShouldPostToTheAlgoEndpointAndReturnTheNegativeId()
    {
        var host = new OkxTestHost();
        host.On("POST", PlaceAlgoPath, OkxTestHost.Data($$"""{"algoId":"{{AlgoId}}","algoClOrdId":"MC1S","sCode":"0","sMsg":""}"""));
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(OkxTestHost.AlgoJson(AlgoId, "live", "1.23", stopLoss: "58000")));

        var result = await host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.StopMarket, 0.0123m, clientOrderId: "MC1S", reduceOnly: true, stopPrice: 58000m);

        Assert.AreEqual(0, host.CountOf("POST", OrderPath), "止损不能发到常规下单接口");
        var body = host.Single("POST", PlaceAlgoPath).Json;
        Assert.AreEqual("1.23", body.GetProperty("sz").GetString(), "数量先换算成张数");
        Assert.AreEqual("-" + AlgoId, result.OrderId, "algo 单在本地用 -algoId 标识");
        Assert.AreEqual("MC1S", result.ClientOrderId);
        Assert.AreEqual("STOP_MARKET", result.Type);
        Assert.AreEqual(58000m, result.StopPrice);
        Assert.AreEqual(0.0123m, result.RequestedQty, "回报给应用的数量是币数");
        Assert.AreEqual("NEW", result.Status);
    }

    [TestMethod]
    public async Task PlaceOrder_TakeProfitMarket_ShouldBeReportedAsATakeProfitOrder()
    {
        var host = new OkxTestHost();
        host.On("POST", PlaceAlgoPath, OkxTestHost.Data($$"""{"algoId":"{{AlgoId}}","algoClOrdId":"MC1T","sCode":"0","sMsg":""}"""));
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(
            OkxTestHost.AlgoJson(AlgoId, "live", "100", takeProfit: "62000", clientOrderId: "MC1T")));

        var result = await host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.TakeProfitMarket, 1m, clientOrderId: "MC1T", reduceOnly: true, stopPrice: 62000m);

        Assert.AreEqual("TAKE_PROFIT_MARKET", result.Type, "界面与对账按类型区分止损 / 止盈");
        Assert.AreEqual(62000m, result.StopPrice);
        Assert.AreEqual(1m, result.RequestedQty);
    }

    [TestMethod]
    public async Task PlaceOrder_AlgoRejectedByItemCode_ShouldBeADefiniteRejection()
    {
        // 外层 code 为 "0" 时拒绝原因在 data[0].sCode；无内层异常 = TradeExecutor 记"明确被拒"
        var host = new OkxTestHost();
        host.On("POST", PlaceAlgoPath, OkxTestHost.Data(
            """{"algoId":"","algoClOrdId":"MC1S","sCode":"51000","sMsg":"Parameter slTriggerPx error"}"""));

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.StopMarket, 0.0123m, stopPrice: 58000m));

        Assert.AreEqual("51000", exception.Code);
        Assert.IsNull(exception.InnerException);
    }

    // ---------- 查单 ----------

    [TestMethod]
    public async Task GetOrder_NegativeId_ShouldQueryTheAlgoEndpointByAlgoId()
    {
        var host = new OkxTestHost();
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(OkxTestHost.AlgoJson(AlgoId, "live", "100", stopLoss: "58000")));

        var result = await host.Client.GetOrderAsync("BTCUSDT", "-" + AlgoId);

        Assert.Contains($"algoId={AlgoId}", host.Single("GET", PlaceAlgoPath).PathAndQuery, "负号是本地标记，发给交易所的是原始 algoId");
        Assert.AreEqual(0, host.CountOf("GET", OrderPath));
        Assert.AreEqual("-" + AlgoId, result.OrderId);
        Assert.AreEqual(1m, result.RequestedQty);
    }

    [TestMethod]
    public async Task GetOrder_TriggeredAlgo_ShouldReportTheChildOrderFillsUnderTheAlgoId()
    {
        // 触发后成交量、均价、手续费都在子订单上；订单 ID 与客户 ID 改回 algo 的，让下游持续按同一个 ID 跟踪
        var host = new OkxTestHost();
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(
            OkxTestHost.AlgoJson(AlgoId, "effective", "123", stopLoss: "58000", childOrderIds: ["880001"])));
        host.On("GET", OrderPath, OkxTestHost.Data(
            OkxTestHost.OrderJson("BTC-USDT-SWAP", "880001", "filled", "123", "123", side: "sell", averagePrice: "57990")));

        var result = await host.Client.GetOrderAsync("BTCUSDT", "-" + AlgoId);

        var childQuery = host.Single("GET", OrderPath).PathAndQuery;
        Assert.Contains("ordId=880001", childQuery);
        Assert.Contains("instId=BTC-USDT-SWAP", childQuery);
        Assert.AreEqual("-" + AlgoId, result.OrderId);
        Assert.AreEqual("MC1S", result.ClientOrderId);
        Assert.AreEqual("FILLED", result.Status);
        Assert.AreEqual(1.23m, result.ExecutedQty, "123 张 × 0.01 = 1.23 BTC");
        Assert.AreEqual(57990m, result.AveragePrice);
        Assert.AreEqual(0.9m, result.FillCommission);
    }

    [TestMethod]
    public async Task GetOrder_AlgoWhoseChildOrderFailed_ShouldBeReportedRejected()
    {
        var host = new OkxTestHost();
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(OkxTestHost.AlgoJson(AlgoId, "order_failed", "100", stopLoss: "58000")));

        var result = await host.Client.GetOrderAsync("BTCUSDT", "-" + AlgoId);

        Assert.AreEqual("REJECTED", result.Status, "这条腿已经死了，不能让交易记录永远停在待成交");
    }

    [TestMethod]
    public async Task GetOrder_UnknownAlgo_ShouldThrowRatherThanPretendTheOrderIsGone()
    {
        var host = new OkxTestHost();
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.Client.GetOrderAsync("BTCUSDT", "-" + AlgoId));
    }

    // ---------- 撤单 ----------

    [TestMethod]
    public async Task CancelOrder_NegativeId_ShouldPostAnArrayToCancelAlgosThenReadTheState()
    {
        var host = new OkxTestHost();
        host.On("POST", CancelAlgosPath, OkxTestHost.Data($$"""{"algoId":"{{AlgoId}}","sCode":"0","sMsg":""}"""));
        host.On("GET", PlaceAlgoPath, OkxTestHost.Data(OkxTestHost.AlgoJson(AlgoId, "canceled", "100", stopLoss: "58000")));

        var result = await host.Client.CancelOrderAsync("BTCUSDT", "-" + AlgoId);

        var body = host.Single("POST", CancelAlgosPath).Json;
        Assert.AreEqual(JsonValueKind.Array, body.ValueKind, "撤条件单的请求体是数组，不是对象");
        Assert.AreEqual(AlgoId, body[0].GetProperty("algoId").GetString());
        Assert.AreEqual("BTC-USDT-SWAP", body[0].GetProperty("instId").GetString());
        Assert.AreEqual(0, host.CountOf("POST", "/api/v5/trade/cancel-order"));
        Assert.AreEqual("CANCELED", result.Status);
        Assert.AreEqual("-" + AlgoId, result.OrderId);
    }

    [TestMethod]
    public async Task CancelOrder_AlgoRejectedByItemCode_ShouldThrowInsteadOfReportingASuccessfulCancel()
    {
        // 外层 code 为 "0" 时撤单失败的原因在 data[0].sCode；只看外层会把"撤单失败"当成成功，保护单其实还挂着
        var host = new OkxTestHost();
        host.On("POST", CancelAlgosPath, OkxTestHost.Data(
            $$"""{"algoId":"{{AlgoId}}","sCode":"51400","sMsg":"Cancellation failed as the order does not exist"}"""));

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.CancelOrderAsync("BTCUSDT", "-" + AlgoId));

        Assert.AreEqual("51400", exception.Code);
        Assert.AreEqual(0, host.CountOf("GET", PlaceAlgoPath), "撤单被拒就不必回查");
    }

    [TestMethod]
    public async Task CancelOrder_RegularOrderRejectedByItemCode_ShouldThrow()
    {
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/cancel-order", OkxTestHost.Data(
            """{"ordId":"7001","clOrdId":"","sCode":"51400","sMsg":"Cancellation failed as the order does not exist"}"""));

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.CancelOrderAsync("BTCUSDT", "7001"));

        Assert.AreEqual("51400", exception.Code);
    }

    // ---------- 挂单列表 ----------

    [TestMethod]
    public async Task GetOpenOrders_ShouldMergeRegularAndAlgoOrdersInCoins()
    {
        // 条件单有独立的列表接口：不合并就看不到保护单，保护单巡检会以为它们都不在而重复挂
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/trade/orders-pending", OkxTestHost.Data(
            OkxTestHost.OrderJson("BTC-USDT-SWAP", "900", "live", "100", "0", orderType: "limit", price: "59000")));
        host.On("GET", "/api/v5/trade/orders-algo-pending", OkxTestHost.Data(
            OkxTestHost.AlgoJson("AL1", "live", "100", stopLoss: "58000")));

        var orders = await host.Client.GetOpenOrdersAsync("BTCUSDT");

        Assert.HasCount(2, orders);
        var regular = orders.Single(order => order.OrderId == "900");
        Assert.AreEqual("LIMIT", regular.Type);
        Assert.AreEqual(1m, regular.RequestedQty, "100 张 × 0.01 = 1 BTC");
        var algo = orders.Single(order => order.OrderId == "-AL1");
        Assert.AreEqual("STOP_MARKET", algo.Type);
        Assert.AreEqual(58000m, algo.StopPrice);
        Assert.AreEqual(1m, algo.RequestedQty);

        var algoQuery = host.Single("GET", "/api/v5/trade/orders-algo-pending").PathAndQuery;
        Assert.Contains("ordType=conditional", algoQuery);
        Assert.Contains("instType=SWAP", algoQuery);
        Assert.Contains("instId=BTC-USDT-SWAP", algoQuery, "按标的过滤要同时作用于两个列表接口");
        Assert.Contains("instId=BTC-USDT-SWAP", host.Single("GET", "/api/v5/trade/orders-pending").PathAndQuery);
    }
}
