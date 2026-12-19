using System.Net;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using static TestMarketAssistant.Crypto.HyperliquidTestHost;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Hyperliquid 下单侧测试：请求形状（市价 = 带价格带的 IOC、触发单、取整、cloid）、
/// 标的白名单与账户模式闸门，以及资金安全链依赖的<b>异常形状契约</b>——
/// 「没有内层异常的 <see cref="FriendlyException"/> = 订单一定没有落地」，其余一律按「结果未知」处理。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HyperliquidOrderPlacementTest
{
    private const string ClientOrderId = "MC0123456789abO";

    private static readonly string[] AllowedRoutes =
    [
        "info:metaAndAssetCtxs", "info:allPerpMetas", "info:spotMeta", "info:userAbstraction", "info:clearinghouseState",
        "info:frontendOpenOrders", "info:orderStatus", "info:userFills", "info:extraAgents",
        "exchange:order", "exchange:cancel", "exchange:updateLeverage"
    ];

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private Task<ExchangeOrderResult> PlaceAsync(
        HyperliquidTestHost host, OrderType type, OrderSide side = OrderSide.Buy, decimal quantity = 0.0123456m,
        decimal? price = null, bool reduceOnly = false, decimal? stopPrice = null, string symbol = "BTCUSDT",
        string? clientOrderId = ClientOrderId) =>
        host.Client.PlaceOrderAsync(symbol, side, type, quantity, price, clientOrderId, reduceOnly, stopPrice: stopPrice, ct: Ct);

    // ---------- 请求形状 ----------

    [TestMethod]
    [DataRow(OrderSide.Buy, true, "60180", DisplayName = "买入：中间价上浮 0.3%")]
    [DataRow(OrderSide.Sell, false, "59820", DisplayName = "卖出：中间价下浮 0.3%")]
    public async Task PlaceOrder_Market_ShouldSendIocLimitInsideTheSlippageBand(OrderSide side, bool isBuy, string expectedPrice)
    {
        using var host = new HyperliquidTestHost();
        var cloid = HyperliquidClientOrderIds.ToCloid(ClientOrderId);
        host.On("exchange:order", PlacedFilled(9002, "0.01234", "60050.0"));
        host.On("info:orderStatus", OrderStatusJson("filled", 9002, OrderBody(9002, size: "0.01234", remaining: "0.0", price: expectedPrice, cloid: cloid)));
        host.On("info:userFills", ArrayOf(FillJson(9002, "60050.0", "0.01234", "0.33")));

        var result = await PlaceAsync(host, OrderType.Market, side);

        var request = host.Single("exchange:order").Json;
        var action = request.GetProperty("action");
        var order = host.Single("exchange:order").FirstOrder;
        Assert.AreEqual("na", action.GetProperty("grouping").GetString(), "各腿独立，不分组");
        Assert.AreEqual(0, order.GetProperty("a").GetInt32(), "BTC 是主 dex 的 0 号资产");
        Assert.AreEqual(side == OrderSide.Buy, order.GetProperty("b").GetBoolean());
        Assert.AreEqual(expectedPrice, order.GetProperty("p").GetString(), "Hyperliquid 没有原生市价单：市价 = 带价格上限的 IOC，价带与执行链的限价滑点一致（0.3%）");
        Assert.AreEqual("0.01234", order.GetProperty("s").GetString(), "数量按币种精度（BTC 5 位）向下取整，不会比请求量更大");
        Assert.IsFalse(order.GetProperty("r").GetBoolean());
        Assert.AreEqual("Ioc", order.GetProperty("t").GetProperty("limit").GetProperty("tif").GetString());
        Assert.AreEqual(cloid, order.GetProperty("c").GetString(), "cloid 由客户订单号确定性推出");
        Assert.AreEqual("FILLED", result.Status);
        Assert.AreEqual(ClientOrderId, result.ClientOrderId);
        Assert.AreEqual(60050m, result.AveragePrice);
        Assert.AreEqual(0.33m, result.FillCommission);
        Assert.AreEqual("USDT", result.CommissionAsset);
    }

    [TestMethod]
    public async Task PlaceOrder_Market_WhenFillDetailsLag_ShouldUseTheAverageFromThePlacementReceipt()
    {
        using var host = new HyperliquidTestHost();
        var cloid = HyperliquidClientOrderIds.ToCloid(ClientOrderId);
        host.On("exchange:order", PlacedFilled(9002, "0.01234", "60050.0"));
        host.On("info:orderStatus", OrderStatusJson("filled", 9002, OrderBody(9002, size: "0.01234", remaining: "0.0", price: "60180", cloid: cloid)));
        host.On("info:userFills", "[]");

        var result = await PlaceAsync(host, OrderType.Market);

        Assert.AreEqual("FILLED", result.Status);
        Assert.AreEqual(0.01234m, result.ExecutedQty);
        Assert.AreEqual(60050m, result.AveragePrice, "成交明细还没同步时，均价取下单回执的成交均价，而不是 IOC 价格带边缘 60180");
        Assert.AreEqual(60050m * 0.01234m, result.CumulativeQuoteQty);
        Assert.AreEqual(0m, result.FillCommission, "手续费只来自成交明细，明细缺席时未知");
        Assert.IsNull(result.CommissionAsset);
    }

    [TestMethod]
    public async Task PlaceOrder_Limit_ShouldUseGtcAndRoundPriceToFiveSignificantDigits()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.Limit, price: 59000.123m);

        var order = host.Single("exchange:order").FirstOrder;
        Assert.AreEqual("59000", order.GetProperty("p").GetString(), "价格最多 5 位有效数字");
        Assert.AreEqual("Gtc", order.GetProperty("t").GetProperty("limit").GetProperty("tif").GetString());
    }

    [TestMethod]
    public async Task PlaceOrder_Limit_ShouldAlsoLimitPriceDecimalsBySymbolPrecision()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.Limit, quantity: 1.23456m, price: 3000.123456m, symbol: "ETHUSDT");

        var order = host.Single("exchange:order").FirstOrder;
        Assert.AreEqual("3000.1", order.GetProperty("p").GetString());
        Assert.AreEqual("1.2345", order.GetProperty("s").GetString(), "ETH 数量 4 位小数");
        Assert.AreEqual(1, order.GetProperty("a").GetInt32(), "ETH 是 1 号资产");
    }

    [TestMethod]
    public async Task PlaceOrder_PostOnly_ShouldUseAlo()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.PostOnlyLimit, price: 59000m);

        Assert.AreEqual("Alo", host.Single("exchange:order").FirstOrder.GetProperty("t").GetProperty("limit").GetProperty("tif").GetString());
    }

    [TestMethod]
    [DataRow(OrderType.StopMarket, "sl", "52200", DisplayName = "止损：触发价下浮 10% 作保护价")]
    [DataRow(OrderType.TakeProfitMarket, "tp", "52200", DisplayName = "止盈同样走触发市价单")]
    public async Task PlaceOrder_TriggerOrders_ShouldBeReduceOnlyTriggerMarketOrders(OrderType type, string expectedKind, string expectedLimitPrice)
    {
        using var host = new HyperliquidTestHost();
        host.On("info:orderStatus", OrderStatusJson("open", 9001, OrderBody(9001, side: "A", orderType: "Stop Market", triggerPrice: "58000.0", price: expectedLimitPrice, reduceOnly: true)));

        var result = await PlaceAsync(host, type, OrderSide.Sell, quantity: 0.01m, reduceOnly: true, stopPrice: 58000.4m);

        var order = host.Single("exchange:order").FirstOrder;
        var trigger = order.GetProperty("t").GetProperty("trigger");
        Assert.IsTrue(trigger.GetProperty("isMarket").GetBoolean());
        Assert.AreEqual("58000", trigger.GetProperty("triggerPx").GetString());
        Assert.AreEqual(expectedKind, trigger.GetProperty("tpsl").GetString());
        Assert.AreEqual(expectedLimitPrice, order.GetProperty("p").GetString());
        Assert.IsTrue(order.GetProperty("r").GetBoolean(), "保护单必须只减仓，否则触发时可能反向开仓");
        Assert.AreEqual("STOP_MARKET", result.Type);
        Assert.IsTrue(result.IsConditional);
    }

    [TestMethod]
    public async Task PlaceOrder_BuyTrigger_ShouldBandAboveTheTriggerPrice()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.StopMarket, OrderSide.Buy, quantity: 0.01m, reduceOnly: true, stopPrice: 62000m);

        Assert.AreEqual("68200", host.Single("exchange:order").FirstOrder.GetProperty("p").GetString(), "平空的保护价在触发价上方，才吃得到卖盘");
    }

    [TestMethod]
    public async Task PlaceOrder_ShouldNeverAddBuilderFeeOrCallAnythingOutsideTheTradingWhitelist()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.Limit, price: 59000m);
        await host.Client.CancelOrderAsync("BTCUSDT", "9001", Ct);
        await host.Client.SetLeverageAsync("BTCUSDT", 5, Ct);
        await host.Client.GetAccountInfoAsync(Ct);

        var order = host.Single("exchange:order").Json;
        Assert.IsFalse(order.GetProperty("action").TryGetProperty("builder", out _), "SDK 默认带 0.01% builder fee（付给库作者），本应用必须显式关闭");
        Assert.IsFalse(order.TryGetProperty("vaultAddress", out _));
        var unexpected = host.Calls.Select(call => call.Route).Distinct().Except(AllowedRoutes).ToList();
        Assert.IsEmpty(unexpected, $"出现了白名单之外的请求（提现 / 转账 / 授权类动作绝不能出现）：{string.Join(", ", unexpected)}");
    }

    [TestMethod]
    public async Task PlaceOrder_ShouldPersistTheCloidMappingBeforeSending_SoRestingOrdersStayRecognizable()
    {
        using var host = new HyperliquidTestHost();
        host.OnTransportFailure("exchange:order");

        await Assert.ThrowsAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Limit, price: 59000m));

        var cloid = HyperliquidClientOrderIds.ToCloid(ClientOrderId);
        var mapping = await host.ClientOrderIds.ResolveAsync([cloid], Ct);
        Assert.AreEqual(ClientOrderId, mapping[cloid], "先写后发：即使这次请求结果未知，后续挂单列表也能认出这是本应用的订单");
    }

    // ---------- 标的白名单与账户模式闸门 ----------

    [TestMethod]
    [DataRow("PEPEUSDT", DisplayName = "HL 的 PEPE 是 kPEPE（千倍计价），按名字硬套会买错价格量级")]
    [DataRow("OLDCOINUSDT", DisplayName = "已下架")]
    [DataRow("BTCUSD", DisplayName = "非 USDT 计价")]
    [DataRow("DOGEUSDT", DisplayName = "HL 没有这个合约")]
    public async Task PlaceOrder_SymbolNotOnTheWhitelist_ShouldBeADefiniteRejectionBeforeAnyOrderIsSent(string symbol)
    {
        using var host = new HyperliquidTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => PlaceAsync(host, OrderType.Market, symbol: symbol));

        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("exchange:order"), "白名单不通过时订单一笔都不能发出");
    }

    [TestMethod]
    public async Task PlaceOrder_MarkPriceDeviatingFromBinanceBeyondTwoPercent_ShouldBeRejected()
    {
        // 以币安同名永续的标记价核对标的身份：两边价格差 2% 以上，说明名字相同但不是同一个资产
        using var host = new HyperliquidTestHost();
        host.BinanceMarkPrices["BTCUSDT"] = "62000.00";

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    [TestMethod]
    [DataRow(OrderSide.Sell, "57000", DisplayName = "平多：中间价下浮 5%")]
    [DataRow(OrderSide.Buy, "63000", DisplayName = "平空：中间价上浮 5%")]
    public async Task PlaceOrder_ReduceOnlyMarket_ShouldSkipTheBinanceCheckAndUseTheWiderExitBand(OrderSide side, string expectedPrice)
    {
        // 离场通道必须始终可达：币安与 Hyperliquid 短时价差拉大（甚至币安不可达）不能挡住平仓；价带放宽到 5%，行情急动时 IOC 才吃得到盘口
        using var host = new HyperliquidTestHost();
        host.BinanceMarkPrices["BTCUSDT"] = "62000.00";

        await PlaceAsync(host, OrderType.Market, side, quantity: 0.01m, reduceOnly: true);

        var order = host.Single("exchange:order").FirstOrder;
        Assert.AreEqual(expectedPrice, order.GetProperty("p").GetString());
        Assert.IsTrue(order.GetProperty("r").GetBoolean());
    }

    [TestMethod]
    public async Task PlaceOrder_ReduceOnlyMarket_WhenBinanceDoesNotListTheSymbol_ShouldStillBeSent()
    {
        using var host = new HyperliquidTestHost();
        host.BinanceMarkPrices.Remove("ETHUSDT");

        await PlaceAsync(host, OrderType.Market, OrderSide.Sell, quantity: 0.5m, reduceOnly: true, symbol: "ETHUSDT");

        Assert.AreEqual(1, host.CountOf("exchange:order"));
    }

    [TestMethod]
    public async Task PlaceOrder_ReduceOnlyMarket_ShouldFindADelistedMarketButOpeningStillCannot()
    {
        using var host = new HyperliquidTestHost();

        await PlaceAsync(host, OrderType.Market, OrderSide.Sell, quantity: 5m, reduceOnly: true, symbol: "OLDCOINUSDT");
        Assert.AreEqual(1, host.CountOf("exchange:order"), "已下架的合约上的仓位仍要能发出平仓单，成交与否由交易所裁决");

        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => PlaceAsync(host, OrderType.Market, OrderSide.Buy, quantity: 5m, symbol: "OLDCOINUSDT"));
        Assert.AreEqual(1, host.CountOf("exchange:order"), "开仓仍然拒绝已下架的合约");
    }

    [TestMethod]
    public async Task PlaceOrder_OnTestnet_ShouldNotCompareWithBinanceMainnetPrices()
    {
        // 测试网价格与主网天然不同，且没有真实资金：不做币安价差核对，否则测试网下不了单
        using var host = new HyperliquidTestHost(verifyAgainstBinance: false);
        host.BinanceMarkPrices["BTCUSDT"] = "62000.00";
        host.BinanceMarkPrices.Remove("ETHUSDT");

        await PlaceAsync(host, OrderType.Market);
        await PlaceAsync(host, OrderType.Market, quantity: 0.5m, symbol: "ETHUSDT", clientOrderId: "MC0123456789abP");

        Assert.AreEqual(2, host.CountOf("exchange:order"));
    }

    [TestMethod]
    public async Task PlaceOrder_WhenTheWhitelistAndTheAccountModeBothFail_ShouldReportTheWhitelistFirst()
    {
        // 白名单与账户模式并发查询，同时失败时的报告顺序固定为先白名单
        using var host = new HyperliquidTestHost();
        host.On("info:userAbstraction", "\"unifiedAccount\"");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => PlaceAsync(host, OrderType.Market, symbol: "DOGEUSDT"));

        StringAssert.Contains(exception.Message, "DOGE");
        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    [TestMethod]
    public async Task PlaceOrder_SymbolMissingOnBinance_ShouldBeADefiniteRejectionNotATransportShape()
    {
        // 币安对不存在的交易对回 400/-1121，被数据层包装成 HttpRequestException；
        // 若原样逃出去，执行链会把「订单从未发出」当成「结果未知」而冻结策略
        using var host = new HyperliquidTestHost();
        host.BinanceMarkPrices.Remove("ETHUSDT");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market, symbol: "ETHUSDT"));

        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    [TestMethod]
    public async Task PlaceOrder_NonStandardAccountMode_ShouldBeADefiniteRejection()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:userAbstraction", "\"unifiedAccount\"");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    [TestMethod]
    [DataRow(OrderType.TrailingStopMarket, DisplayName = "追踪止损：Hyperliquid 没有对应物")]
    [DataRow(OrderType.StopLoss, DisplayName = "现货条件单类型")]
    [DataRow(OrderType.TakeProfit, DisplayName = "现货条件单类型")]
    public async Task PlaceOrder_UnsupportedOrderTypes_ShouldBeRejectedWithoutAnyNetworkCall(OrderType type)
    {
        using var host = new HyperliquidTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, type, price: 59000m));

        Assert.IsNull(exception.InnerException);
        Assert.IsEmpty(host.Calls);
    }

    [TestMethod]
    public async Task PlaceOrder_QuantityBelowPrecision_ShouldBeRejectedInsteadOfSendingZero()
    {
        using var host = new HyperliquidTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market, quantity: 0.000001m));

        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    [TestMethod]
    public async Task PlaceOrder_LimitWithoutPrice_OrTriggerWithoutStopPrice_ShouldBeRejected()
    {
        using var host = new HyperliquidTestHost();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Limit));
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.StopMarket, OrderSide.Sell, reduceOnly: true));

        Assert.AreEqual(0, host.CountOf("exchange:order"));
    }

    // ---------- 异常形状契约（资金安全链） ----------

    [TestMethod]
    public async Task PlaceOrder_PostOnlyThatWouldTake_ShouldBeThePostOnlyWouldTakeException()
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", PlacedRejected("Post only order would have immediately matched, bbo was 58999.0@59000.0"));

        var exception = await Assert.ThrowsExactlyAsync<PostOnlyWouldTakeException>(
            () => PlaceAsync(host, OrderType.PostOnlyLimit, price: 59000m));

        Assert.IsNull(exception.InnerException, "这是明确拒单：订单没有落地，可以按策略换价重试");
    }

    [TestMethod]
    [DataRow("Order must have minimum value of $10. asset=0", DisplayName = "SDK 已归类的业务拒绝")]
    [DataRow("Insufficient margin to place order. asset=0", DisplayName = "保证金不足")]
    [DataRow("Reduce only order would increase position. asset=0", DisplayName = "SDK 未归类的业务拒绝也是明确拒绝")]
    [DataRow("Some message nobody has seen before", DisplayName = "从未见过的拒绝文案：HTTP 200 + 单笔错误就是交易所的明确答复")]
    public async Task PlaceOrder_ExchangeRejectsTheOrder_ShouldBeADefiniteRejection(string message)
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", PlacedRejected(message));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        Assert.IsNull(exception.InnerException, "没有内层异常 = 执行链判定订单一定没有落地，并据此标记拒绝、不再重发");
        Assert.AreEqual(1, host.CountOf("exchange:order"), "适配器自己不重发");
    }

    [TestMethod]
    public async Task PlaceOrder_TopLevelErrorResponse_ShouldBeADefiniteRejection()
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", """{"status":"err","response":"User or API Wallet 0x0000000000000000000000000000000000000001 does not exist."}""");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, DisplayName = "4xx：请求被明确拒绝")]
    [DataRow(HttpStatusCode.TooManyRequests, DisplayName = "限流：请求没有被处理")]
    public async Task PlaceOrder_ClientErrorStatus_ShouldBeADefiniteRejection(HttpStatusCode status)
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", "rejected", status);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.RequestTimeout)]
    public async Task PlaceOrder_ServerErrorStatus_ShouldBeAnUnknownOutcome(HttpStatusCode status)
    {
        // 5xx / 408：请求可能已经被交易所处理。必须带内层异常，执行链才会改走按 cloid 的收敛查询并冻结自动重试
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", "oops", status);

        var exception = await Assert.ThrowsAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        AssertUnknownOutcome(exception);
    }

    [TestMethod]
    public async Task PlaceOrder_TransportFailure_ShouldBeAnUnknownOutcome()
    {
        using var host = new HyperliquidTestHost();
        host.OnTransportFailure("exchange:order");

        var exception = await Assert.ThrowsAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        AssertUnknownOutcome(exception);
        Assert.AreEqual(1, host.CountOf("exchange:order"), "传输失败后适配器不得自行重发：结果未知时重发 = 可能重复下单");
    }

    [TestMethod]
    public async Task PlaceOrder_Timeout_ShouldBeAnUnknownOutcome()
    {
        using var host = new HyperliquidTestHost();
        host.OnTransportFailure("exchange:order", new TaskCanceledException("simulated timeout", new TimeoutException()));

        var exception = await Assert.ThrowsAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Market));

        AssertUnknownOutcome(exception);
    }

    [TestMethod]
    public async Task PlaceOrder_AcceptedButDetailLookupFails_ShouldNeverLookLikeADefiniteRejection()
    {
        // 订单已被受理（拿到了 oid），回查详情失败：若以「明确拒单」的形状抛出，执行链会重发一笔已经落地的订单
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", PlacedResting(9003));
        host.On("info:orderStatus", """{"status":"unknownOid"}""");

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => PlaceAsync(host, OrderType.Limit, price: 59000m));

        StringAssert.Contains(exception.Message, "9003");
        Assert.IsInstanceOfType<FriendlyException>(exception.InnerException);
    }

    [TestMethod]
    public async Task PlaceOrder_AcceptedButDetailLookupHitsNetworkFailure_ShouldStayAnUnknownOutcome()
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:order", PlacedResting(9004));
        host.OnTransportFailure("info:orderStatus");

        var exception = await Assert.ThrowsAsync<FriendlyException>(() => PlaceAsync(host, OrderType.Limit, price: 59000m));

        AssertUnknownOutcome(exception);
    }

    /// <summary>与 <c>TradeExecutor</c> 一致的判定：带内层异常，且沿链能认出传输类异常。</summary>
    private static void AssertUnknownOutcome(Exception exception)
    {
        Assert.IsNotNull(exception.InnerException, "没有内层异常会被执行链当成「订单一定没有落地」");
        Assert.IsTrue(TradeExecutor.IsTransient(exception), "传输类异常必须沿 InnerException 链能被识别，API 健康度与重试分类才会生效");
    }
}
