using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Models;
using HlOrderStatus = HyperLiquid.Net.Enums.OrderStatus;
using static TestMarketAssistant.Crypto.HyperliquidTestHost;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Hyperliquid 适配器的读取侧与口径归一测试（真实 SDK 接桩 HTTP，不访问真实网络）。
/// 重点是与币安 / OKX 对账口径对齐的几处：USDC 按 1:1 标注为 USDT、持仓数量带符号、
/// 订单状态沿用币安词汇、cloid 与客户订单号的往返、撤单后回读真实终态。
/// 下单与异常形状见 <see cref="HyperliquidOrderPlacementTest"/>。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HyperliquidAdapterTest
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public void Capabilities_ShouldBeFuturesWithoutTrailingStop()
    {
        using var host = new HyperliquidTestHost();

        Assert.IsTrue(host.Client.IsFutures);
        Assert.IsFalse(host.Client.SupportsTrailingStop, "Hyperliquid 没有交易所侧追踪止损，调用方必须在创建与下单两侧拒绝");
    }

    // ---------- 账户与持仓 ----------

    [TestMethod]
    public async Task GetAccountInfo_ShouldReportUsdcAsUsdtWithBinanceFuturesSemantics()
    {
        using var host = new HyperliquidTestHost();

        var account = await host.Client.GetAccountInfoAsync(Ct);

        var balance = account.Balances.Single();
        Assert.IsTrue(account.CanTrade);
        Assert.AreEqual("USDT", balance.Asset, "永续以 USDC 结算，按 1:1 标注为 USDT，日统计与风控才认得");
        Assert.AreEqual(900m, balance.Free, "Free = 可提取");
        Assert.AreEqual(100m, balance.Locked, "Locked = 钱包余额（账户价值 1012.5 − 未实现盈亏 12.5）− 可提取");
        Assert.AreEqual(
            host.AccountAddress,
            host.Single("info:clearinghouseState").Json.GetProperty("user").GetString(),
            "账户数据必须用主账户地址查询，Agent 钱包没有账户数据");
    }

    [TestMethod]
    [DataRow("unifiedAccount")]
    [DataRow("portfolioMargin")]
    [DataRow("dexAbstraction")]
    public async Task GetAccountInfo_NonStandardAccountMode_ShouldNotBeTradable(string abstraction)
    {
        using var host = new HyperliquidTestHost();
        host.On("info:userAbstraction", $"\"{abstraction}\"");

        var account = await host.Client.GetAccountInfoAsync(Ct);

        Assert.IsFalse(account.CanTrade, "统一账户 / 组合保证金下永续余额口径不同，不能当作可交易");
    }

    [TestMethod]
    public async Task GetPositions_ShouldMapSignedQuantityMarkPriceAndIsolatedMargin()
    {
        using var host = new HyperliquidTestHost();

        var position = (await host.Client.GetPositionsAsync(ct: Ct)).Single();

        Assert.AreEqual("BTCUSDT", position.Symbol);
        Assert.AreEqual("BOTH", position.PositionSide, "单向持仓，与币安合约同构");
        Assert.AreEqual(-0.01m, position.PositionAmt, "空头为负数");
        Assert.AreEqual(61000m, position.EntryPrice);
        Assert.AreEqual(60000m, position.MarkPrice, "持仓不带标记价，由持仓价值 600 / 数量 0.01 反推");
        Assert.AreEqual(12.5m, position.UnRealizedProfit);
        Assert.AreEqual(10m, position.Leverage);
        Assert.AreEqual("isolated", position.MarginType);
        Assert.AreEqual(0.01m, position.MaxQty);
        Assert.AreEqual(66500m, position.LiquidationPrice);
    }

    [TestMethod]
    [DataRow("BTCUSDT", 1)]
    [DataRow("btcusdt", 1)]
    [DataRow("ETHUSDT", 0)]
    public async Task GetPositions_WithSymbol_ShouldOnlyReturnThatSymbol(string symbol, int expectedCount)
    {
        using var host = new HyperliquidTestHost();

        var positions = await host.Client.GetPositionsAsync(symbol, Ct);

        Assert.HasCount(expectedCount, positions);
    }

    // ---------- 挂单 ----------

    [TestMethod]
    public async Task GetOpenOrders_ShouldRestoreClientOrderIdsAndSkipSpotOrders()
    {
        using var host = new HyperliquidTestHost();
        var stopCloid = await host.ClientOrderIds.RememberAsync("MC0123456789abS", Ct);
        host.On("info:frontendOpenOrders", ArrayOf(
            OrderBody(11, side: "A", size: "0.01", remaining: "0.01", orderType: "Stop Market", cloid: stopCloid, price: "54000.0", triggerPrice: "60000.0", reduceOnly: true),
            OrderBody(12, size: "0.5", remaining: "0.2", cloid: "0x" + new string('a', 32)),
            OrderBody(13, coin: "@107")));

        var orders = await host.Client.GetOpenOrdersAsync(ct: Ct);

        Assert.HasCount(2, orders, "现货挂单不属于合约适配器");
        var stop = orders.Single(order => order.OrderId == "11");
        Assert.AreEqual("MC0123456789abS", stop.ClientOrderId, "cloid 必须映射回应用的客户订单号，条件单对账才认得出自己的单");
        Assert.AreEqual("STOP_MARKET", stop.Type);
        Assert.IsTrue(stop.IsConditional);
        Assert.AreEqual(60000m, stop.StopPrice);
        Assert.AreEqual("SELL", stop.Side);
        Assert.AreEqual("NEW", stop.Status);

        var foreign = orders.Single(order => order.OrderId == "12");
        Assert.AreEqual(string.Empty, foreign.ClientOrderId, "不是本应用下的单，映射表里查不到");
        Assert.AreEqual("PARTIALLY_FILLED", foreign.Status);
        Assert.AreEqual(0.3m, foreign.ExecutedQty);
    }

    [TestMethod]
    public async Task GetOpenOrders_WithSymbol_ShouldFilterByCoin()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:frontendOpenOrders", ArrayOf(OrderBody(11), OrderBody(12, coin: "ETH", price: "3000.0")));

        var orders = await host.Client.GetOpenOrdersAsync("ETHUSDT", Ct);

        Assert.AreEqual("12", orders.Single().OrderId);
    }

    // ---------- 订单查询 ----------

    [TestMethod]
    public async Task GetOrder_Filled_ShouldReportAveragePriceAndFeesLabelledUsdt()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:orderStatus", OrderStatusJson("filled", 21, OrderBody(21, size: "0.03", remaining: "0.0", price: "60180.0")));
        host.On("info:userFills", ArrayOf(
            FillJson(21, "60000.0", "0.01", "0.27"),
            FillJson(21, "60030.0", "0.02", "0.54"),
            FillJson(99, "1.0", "1.0", "9.0")));

        var order = await host.Client.GetOrderAsync("BTCUSDT", "21", Ct);

        Assert.AreEqual("FILLED", order.Status);
        Assert.AreEqual("21", order.OrderId);
        Assert.AreEqual(0.03m, order.ExecutedQty);
        Assert.AreEqual(1800.6m, order.CumulativeQuoteQty);
        Assert.AreEqual(1800.6m / 0.03m, order.AveragePrice, "均价 = 成交额 / 成交量，只取本订单的成交");
        Assert.AreEqual(0.81m, order.FillCommission, "只累计本订单的手续费");
        Assert.AreEqual("USDT", order.CommissionAsset, "日统计只累计 USDT 手续费，USDC 必须按 1:1 标注为 USDT");
    }

    [TestMethod]
    public async Task GetOrder_Open_ShouldNotFetchFills()
    {
        using var host = new HyperliquidTestHost();

        var order = await host.Client.GetOrderAsync("BTCUSDT", "9001", Ct);

        Assert.AreEqual("NEW", order.Status);
        Assert.AreEqual(0, host.CountOf("info:userFills"), "没有成交就不必查成交明细");
        Assert.IsNull(order.CommissionAsset);
        Assert.AreEqual(9001L, host.Single("info:orderStatus").Json.GetProperty("oid").GetInt64(), "按交易所订单号查询");
    }

    [TestMethod]
    public async Task GetOrderByClientOrderId_ShouldQueryByDeterministicCloidAndMapBack()
    {
        using var host = new HyperliquidTestHost();
        const string clientOrderId = "MC0123456789abS";
        var cloid = await host.ClientOrderIds.RememberAsync(clientOrderId, Ct);
        host.On("info:orderStatus", OrderStatusJson("open", 31, OrderBody(31, cloid: cloid)));

        var order = await host.Client.GetOrderByClientOrderIdAsync("BTCUSDT", clientOrderId, Ct);

        Assert.AreEqual(HyperliquidClientOrderIds.ToCloid(clientOrderId), host.Single("info:orderStatus").Json.GetProperty("oid").GetString(),
            "cloid 由客户订单号确定性推出，回查不依赖映射表（映射写入失败的最坏情形也能找回订单）");
        Assert.AreEqual(clientOrderId, order.ClientOrderId);
    }

    [TestMethod]
    public async Task GetOrderByClientOrderId_UnknownToExchange_ShouldThrowFriendlyWithoutInnerException()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:orderStatus", """{"status":"unknownOid"}""");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => host.Client.GetOrderByClientOrderIdAsync("BTCUSDT", "MC0123456789abS", Ct));

        Assert.IsNull(exception.InnerException, "交易所查无此单是明确答复；执行链据此判定「订单未落地」或交给人工，而不是当作传输故障重试");
    }

    [TestMethod]
    public void MapStatus_ShouldCoverEveryStatusTheSdkKnows()
    {
        // SDK 升级新增状态时，这里会失败，逼着显式决定它在币安词汇里对应什么，而不是静默当成挂单中
        var unmapped = Enum.GetValues<HlOrderStatus>()
            .Where(status =>
            {
                try
                {
                    HyperliquidExchangeClient.MapStatus(status, executedQuantity: 0);
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            })
            .ToList();

        Assert.IsEmpty(unmapped, $"这些 SDK 订单状态没有映射：{string.Join(", ", unmapped)}");
    }

    [TestMethod]
    [DataRow(HlOrderStatus.Open, 0, "NEW")]
    [DataRow(HlOrderStatus.Open, 1, "PARTIALLY_FILLED")]
    [DataRow(HlOrderStatus.Triggered, 0, "NEW")]
    [DataRow(HlOrderStatus.WaitingTrigger, 0, "NEW")]
    [DataRow(HlOrderStatus.Filled, 1, "FILLED")]
    [DataRow(HlOrderStatus.Canceled, 1, "CANCELED", DisplayName = "撤单前部分成交仍是 CANCELED，已成交数量另见 ExecutedQty")]
    [DataRow(HlOrderStatus.MarginCanceled, 0, "CANCELED")]
    [DataRow(HlOrderStatus.RejectedSiblingFilledCanceled, 0, "CANCELED", DisplayName = "同组订单已成交导致的撤销是撤销，不是拒单")]
    [DataRow(HlOrderStatus.Rejected, 0, "REJECTED")]
    [DataRow(HlOrderStatus.ReduceOnlyRejected, 0, "REJECTED")]
    [DataRow(HlOrderStatus.RejectedBadPrice, 0, "REJECTED")]
    public void MapStatus_ShouldUseBinanceVocabulary(HlOrderStatus status, int executed, string expected)
    {
        Assert.AreEqual(expected, HyperliquidExchangeClient.MapStatus(status, executed));
    }

    [TestMethod]
    public void MapStatus_UnknownStatus_ShouldFailLoudlyInsteadOfGuessing()
    {
        // SDK 对交易所新增的状态串给出未定义枚举值；默认成挂单中会让订单永远挂着，默认成成交则会误记成交
        Assert.ThrowsExactly<InvalidOperationException>(() => HyperliquidExchangeClient.MapStatus((HlOrderStatus)(-9), 0));
    }

    // ---------- 撤单与杠杆 ----------

    [TestMethod]
    public async Task CancelOrder_ShouldReturnTheRealFinalStateNotAnAssumedCanceled()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:orderStatus", OrderStatusJson("canceled", 41, OrderBody(41, size: "0.05", remaining: "0.03")));
        host.On("info:userFills", ArrayOf(FillJson(41, "60000.0", "0.02", "0.54")));

        var result = await host.Client.CancelOrderAsync("BTCUSDT", "41", Ct);

        var cancel = host.Single("exchange:cancel").Json.GetProperty("action").GetProperty("cancels")[0];
        Assert.AreEqual(41L, cancel.GetProperty("o").GetInt64());
        Assert.AreEqual(0, cancel.GetProperty("a").GetInt32(), "BTC 是主 dex 的 0 号资产");
        Assert.AreEqual("CANCELED", result.Status);
        Assert.AreEqual(0.02m, result.ExecutedQty, "撤单前已成交的部分必须如实回读，超时对账服务据此记账");
    }

    [TestMethod]
    public async Task CancelOrder_AlreadyFilledOrCanceled_ShouldThrowFriendlyWithoutInnerException()
    {
        using var host = new HyperliquidTestHost();
        host.On("exchange:cancel", """{"status":"ok","response":{"type":"cancel","data":{"statuses":[{"error":"Order was never placed, already canceled, or filled."}]}}}""");

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.CancelOrderAsync("BTCUSDT", "41", Ct));

        Assert.IsNull(exception.InnerException, "交易所明确答复订单已不在簿上：撤单没有生效，状态以回查为准");
        Assert.AreEqual(0, host.CountOf("info:orderStatus"));
    }

    [TestMethod]
    public async Task CancelOrder_ShouldNotRequireTheSymbolToPassTheWhitelist()
    {
        // 撤单必须撤得掉任何已有挂单：标的下架 / 标记价偏离时，白名单不能挡住撤单
        using var host = new HyperliquidTestHost();
        host.BinanceMarkPrices.Clear();
        host.On("info:orderStatus", OrderStatusJson("canceled", 42, OrderBody(42, coin: "OLDCOIN", price: "1.0")));

        var result = await host.Client.CancelOrderAsync("OLDCOINUSDT", "42", Ct);

        Assert.AreEqual("CANCELED", result.Status);
    }

    [TestMethod]
    [DataRow(50, 40, DisplayName = "超出该币种上限时取上限")]
    [DataRow(10, 10, DisplayName = "未超出时原样")]
    public async Task SetLeverage_ShouldUseIsolatedMarginAndClampToTheSymbolMaximum(int requested, int expected)
    {
        using var host = new HyperliquidTestHost();

        await host.Client.SetLeverageAsync("BTCUSDT", requested, Ct);

        var action = host.Single("exchange:updateLeverage").Json.GetProperty("action");
        Assert.AreEqual(expected, action.GetProperty("leverage").GetInt32());
        Assert.IsFalse(action.GetProperty("isCross").GetBoolean(), "统一逐仓：与 D5 约定一致，爆仓只波及单个标的");
    }

    // ---------- 凭证与能力闸门 ----------

    [TestMethod]
    public async Task WithoutCredentials_ShouldFailFriendlyBeforeAnyNetworkCall()
    {
        using var host = new HyperliquidTestHost(credentialsConfigured: false);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.GetAccountInfoAsync(Ct));

        Assert.IsNull(exception.InnerException);
        StringAssert.Contains(exception.Message, "Agent 钱包");
        Assert.IsEmpty(host.Calls);
    }

    [TestMethod]
    public async Task Credentials_ShouldBeReadOnEveryCall_SoSavingNewOnesNeedsNoRebuild()
    {
        using var host = new HyperliquidTestHost();
        await host.Client.GetPositionsAsync(ct: Ct);

        host.Credential = host.Credential! with { AccountAddress = "0x" + new string('b', 40) };
        await host.Client.GetPositionsAsync(ct: Ct);

        Assert.AreEqual(
            "0x" + new string('b', 40),
            host.Calls.Last(call => call.Route == "info:clearinghouseState").Json.GetProperty("user").GetString());
    }

    [TestMethod]
    public async Task PlaceSpotOco_ShouldBeNotSupported()
    {
        using var host = new HyperliquidTestHost();

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => host.Client.PlaceSpotOcoAsync(
            "BTCUSDT", OrderSide.Sell, 0.01m, "MC1S", 50000m, "MC1T", 70000m, Ct));
    }
}
