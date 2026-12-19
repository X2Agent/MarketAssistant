using System.Net;
using System.Text;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// OKX 适配器的纯计算与协议层测试（桩 HTTP，不访问真实网络）。
/// 重点是几处币安没有、写错会静默失效的地方：Base64 签名、clOrdId 32 字符上限、
/// 条件单走 algo 接口（不是常规下单的一种类型）、模拟盘请求头、业务拒绝与传输故障的异常形状。
/// 张数 / 币数换算见 <see cref="OkxContractUnitTest"/>，条件单流程见 <see cref="OkxAlgoOrderTest"/>。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class OkxAdapterTest
{
    private const string SecretKey = OkxTestHost.SecretKey;
    private const string Passphrase = OkxTestHost.Passphrase;

    // ---------- 签名 ----------

    [TestMethod]
    public void Sign_ShouldBeBase64HmacOfTimestampMethodPathBody()
    {
        // 手算期望值：HMAC-SHA256(secret, payload) 再 Base64。
        // 用 hex 或漏掉 body 都会得到 50113 Invalid Sign，而不是"签名算法错误"，很难排查。
        const string timestamp = "2020-12-08T09:08:57.715Z";
        const string method = "GET";
        const string path = "/api/v5/account/balance?ccy=BTC";
        const string body = "";

        var signature = OkxAuthService.Sign(timestamp, method, path, body, SecretKey);

        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(SecretKey));
        var expected = Convert.ToBase64String(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(timestamp + method + path + body)));

        Assert.AreEqual(expected, signature);
        Assert.IsFalse(signature.All(Uri.IsHexDigit), "OKX 用 Base64，不是币安那样的 hex");
    }

    [TestMethod]
    public void Sign_ShouldIncludeBodyForPost()
    {
        const string timestamp = "2020-12-08T09:08:57.715Z";
        var withoutBody = OkxAuthService.Sign(timestamp, "POST", "/api/v5/trade/order", "", SecretKey);
        var withBody = OkxAuthService.Sign(timestamp, "POST", "/api/v5/trade/order", """{"instId":"BTC-USDT-SWAP"}""", SecretKey);

        Assert.AreNotEqual(withoutBody, withBody, "POST 的 body 必须参与签名");
    }

    [TestMethod]
    public void FormatTimestamp_ShouldBeIso8601WithMillisecondsAndZ()
    {
        var text = OkxAuthService.FormatTimestamp(1_795_968_000_000);

        Assert.AreEqual("2026-11-29T16:00:00.000Z", text);
    }

    [TestMethod]
    public void SecretAndPassphrase_ShouldRoundTripThroughTheTwoPartStore()
    {
        var combined = OkxAuthService.CombineSecret(SecretKey, Passphrase);
        var (secret, passphrase) = OkxAuthService.SplitSecret(combined);

        Assert.AreEqual(SecretKey, secret);
        Assert.AreEqual(Passphrase, passphrase);
    }

    [TestMethod]
    public void SplitSecret_WithoutSeparator_MeansPassphraseMissing()
    {
        var (secret, passphrase) = OkxAuthService.SplitSecret("only-secret");

        Assert.AreEqual("only-secret", secret);
        Assert.AreEqual(string.Empty, passphrase, "没有分隔符说明从未配置过 passphrase");
    }

    // ---------- 符号转换 ----------

    [TestMethod]
    [DataRow("BTCUSDT", "BTC-USDT-SWAP")]
    [DataRow("btcusdt", "BTC-USDT-SWAP")]
    [DataRow("PEPEUSDT", "PEPE-USDT-SWAP", DisplayName = "OKX 没有千倍合约命名，PEPE 就是 PEPE-USDT-SWAP")]
    [DataRow("BTC-USDT-SWAP", "BTC-USDT-SWAP")]
    public void ToInstrument_ShouldMapToOkxNaming(string input, string expected)
    {
        Assert.AreEqual(expected, OkxAccountService.ToInstrument(input));
    }

    [TestMethod]
    [DataRow("BTC-USDT-SWAP", "BTCUSDT")]
    [DataRow("PEPE-USDT-SWAP", "PEPEUSDT")]
    public void FromInstrument_ShouldMapBackToAppSymbol(string input, string expected)
    {
        Assert.AreEqual(expected, OkxAccountService.FromInstrument(input));
    }

    // ---------- 常规下单请求体（数量已是张数） ----------

    [TestMethod]
    public void BuildOrderBody_Market_ShouldUseMarketOrdTypeAndNetPosition()
    {
        var body = OkxAccountService.BuildOrderBody(
            "BTC-USDT-SWAP", OrderSide.Buy, OrderType.Market, 1.23m, null, "MCabcS", reduceOnly: false);

        StringAssert.Contains(body, "\"ordType\":\"market\"");
        StringAssert.Contains(body, "\"posSide\":\"net\"", "净持仓模式");
        StringAssert.Contains(body, "\"tdMode\":\"isolated\"");
        StringAssert.Contains(body, "\"instId\":\"BTC-USDT-SWAP\"");
        StringAssert.Contains(body, "\"side\":\"buy\"");
        StringAssert.Contains(body, "\"sz\":\"1.23\"");
        StringAssert.Contains(body, "\"clOrdId\":\"MCabcS\"");
        Assert.DoesNotContain("reduceOnly", body, "没要求只减仓就不带这个字段");
    }

    [TestMethod]
    public void BuildOrderBody_ReduceOnly_ShouldBeAJsonBooleanLikeTheAlgoEndpoint()
    {
        var body = OkxAccountService.BuildOrderBody(
            "BTC-USDT-SWAP", OrderSide.Sell, OrderType.Market, 1m, null, null, reduceOnly: true);

        StringAssert.Contains(body, "\"reduceOnly\":true");
        Assert.DoesNotContain("\"reduceOnly\":\"true\"", body, "文档类型是 Boolean，不发字符串");
    }

    [TestMethod]
    public void BuildOrderBody_PostOnly_ShouldUsePostOnlyOrdType()
    {
        var body = OkxAccountService.BuildOrderBody(
            "BTC-USDT-SWAP", OrderSide.Buy, OrderType.PostOnlyLimit, 1m, 59000m, null, false);

        StringAssert.Contains(body, "\"ordType\":\"post_only\"");
        StringAssert.Contains(body, "\"px\":\"59000\"");
    }

    [TestMethod]
    public void BuildOrderBody_LimitWithoutPrice_ShouldBeADefiniteLocalRejection()
    {
        var exception = Assert.ThrowsExactly<FriendlyException>(() => OkxAccountService.BuildOrderBody(
            "BTC-USDT-SWAP", OrderSide.Buy, OrderType.Limit, 1m, null, null, false));

        Assert.IsNull(exception.InnerException, "订单从未发出：无内层异常才是执行链判定「明确被拒」的依据");
    }

    [TestMethod]
    [DataRow(OrderType.StopMarket, DisplayName = "止损是 order-algo，不是常规下单的一种类型")]
    [DataRow(OrderType.TakeProfitMarket, DisplayName = "止盈同理")]
    [DataRow(OrderType.TrailingStopMarket, DisplayName = "追踪止损在 OKX 是 move_stop，v1 明确不支持")]
    [DataRow(OrderType.StopLoss, DisplayName = "现货条件单类型：适配器只做合约，不能悄悄当成合约单")]
    public void BuildOrderBody_NonPlainOrderTypes_AreRejected(OrderType type)
    {
        var exception = Assert.ThrowsExactly<FriendlyException>(() => OkxAccountService.BuildOrderBody(
            "BTC-USDT-SWAP", OrderSide.Sell, type, 1m, null, null, false));

        Assert.IsNull(exception.InnerException);
    }

    // ---------- 客户端能力与本地拒绝 ----------

    [TestMethod]
    public void OkxClient_ShouldDeclare32CharacterLimit()
    {
        var client = new OkxTestHost().Client;

        Assert.AreEqual(32, client.ClientOrderIdMaxLength);
        Assert.IsFalse(client.SupportsTrailingStop, "OKX 的 move_stop 与币安语义不同，v1 不支持");
        Assert.IsTrue(client.IsFutures);
    }

    [TestMethod]
    public async Task PlaceOrder_TooLongClientOrderId_ShouldFailLocallyInsteadOfTruncating()
    {
        var host = new OkxTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m, clientOrderId: new string('a', 33)));

        Assert.IsNull(exception.InnerException, "订单从未发出，必须是「明确被拒」的形状，否则执行链会回查不到订单而冻结交易对");
        Assert.IsEmpty(host.Calls, "截断会让不同策略的条件单碰撞成同一个 ID，必须在发请求之前就失败");
    }

    [TestMethod]
    public async Task PlaceOrder_TrailingStop_ShouldBeRejectedBeforeAnyRequest()
    {
        var host = new OkxTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.TrailingStopMarket, 0.01m, trailingDelta: 100));

        Assert.IsNull(exception.InnerException);
        Assert.IsEmpty(host.Calls);
    }

    // ---------- 订单映射 ----------

    [TestMethod]
    public void MapOrder_ShouldTranslateStateAndType()
    {
        var details = new OkxOrderDetails
        {
            InstrumentId = "BTC-USDT-SWAP",
            OrderId = "-12345",
            ClientOrderId = "MCabcS",
            Side = "sell",
            OrderType = "conditional",
            State = "live",
            // Size 是张数（1 张 = 0.01 BTC）；对外必须取换算后的币数，读原始字段会差两个数量级
            Size = "1",
            Quantity = 0.01m,
            AccumulatedFillSize = "0",
            Price = "",
            AveragePrice = "",
            StopLossTriggerPrice = "58000",
            Fee = "-0.01",
            FeeCurrency = "USDT"
        };

        var result = OkxExchangeClient.MapOrder(details);

        Assert.AreEqual("BTCUSDT", result.Symbol, "对外用应用内部符号，不是 OKX 的合约名");
        Assert.AreEqual("NEW", result.Status, "OKX 的 live 对应币安的 NEW");
        Assert.AreEqual("SELL", result.Side);
        Assert.AreEqual("STOP_MARKET", result.Type);
        Assert.AreEqual(58000m, result.StopPrice);
        Assert.AreEqual(0.01m, result.RequestedQty, "取换算后的币数，不是原始张数");
        Assert.AreEqual(0.01m, result.FillCommission, "手续费取绝对值");
        Assert.AreEqual("USDT", result.CommissionAsset);
        Assert.IsTrue(result.IsConditional);
    }

    [TestMethod]
    public void MapOrder_TakeProfitLeg_ShouldBeTakeProfitMarket()
    {
        // UI 与对账按类型区分止损 / 止盈；一张 algo 单只带一条腿，止盈腿只有 tpTriggerPx
        var details = new OkxOrderDetails
        {
            InstrumentId = "BTC-USDT-SWAP",
            OrderId = "-12346",
            ClientOrderId = "MCabcT",
            Side = "sell",
            OrderType = "conditional",
            State = "live",
            TakeProfitTriggerPrice = "62000"
        };

        var result = OkxExchangeClient.MapOrder(details);

        Assert.AreEqual("TAKE_PROFIT_MARKET", result.Type);
        Assert.AreEqual(62000m, result.StopPrice);
    }

    [TestMethod]
    [DataRow("live", "NEW")]
    [DataRow("filled", "FILLED")]
    [DataRow("partially_filled", "PARTIALLY_FILLED")]
    [DataRow("canceled", "CANCELED")]
    [DataRow("order_failed", "REJECTED", DisplayName = "条件单触发后子单下不出去：这条腿已经死了，不能停在待成交")]
    public void MapState_ShouldNormalizeToBinanceVocabulary(string okxState, string expected)
    {
        Assert.AreEqual(expected, OkxExchangeClient.MapState(okxState));
    }

    // ---------- 模拟盘请求头 ----------

    [TestMethod]
    public async Task AddAuthHeaders_LiveFutures_ShouldNotSendSimulatedHeader()
    {
        var host = new OkxTestHost(TradingMode.LiveFutures);

        await host.Client.GetAccountInfoAsync();

        var request = host.Calls.Single().Request;
        Assert.IsTrue(request.Headers.Contains("OK-ACCESS-KEY"));
        Assert.IsTrue(request.Headers.Contains("OK-ACCESS-SIGN"));
        Assert.IsTrue(request.Headers.Contains("OK-ACCESS-PASSPHRASE"));
        Assert.IsFalse(
            request.Headers.Contains("x-simulated-trading"),
            "实盘不能带模拟盘头，否则会以为在动真钱其实在模拟盘（反向则更危险）");
    }

    [TestMethod]
    public async Task AddAuthHeaders_Simulated_ShouldSendSimulatedHeader()
    {
        var host = new OkxTestHost(TradingMode.FuturesTestnet);

        await host.Client.GetAccountInfoAsync();

        Assert.IsTrue(
            host.Calls.Single().Request.Headers.Contains("x-simulated-trading"),
            "模拟盘靠请求头区分，漏掉就是拿虚拟策略打真钱");
    }

    // ---------- 错误码语义与异常形状（资金安全契约） ----------

    [TestMethod]
    public async Task PlaceOrder_RejectedBySellCode_ShouldThrowEvenWhenCodeIsZero()
    {
        // OKX 下单即使 code=="0"，也可能在 data[0].sCode 里带拒单原因
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/order", OkxTestHost.Data(
            """{"ordId":"","clOrdId":"MCabcS","sCode":"51008","sMsg":"Insufficient balance"}"""));

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        Assert.AreEqual("51008", exception.Code);
        Assert.IsNull(
            exception.InnerException,
            "无内层异常的 FriendlyException 是 TradeExecutor 判定\"明确被拒\"的唯一依据；带内层会被当成状态未知而冻结交易对");
        Assert.IsInstanceOfType<FriendlyException>(exception);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.RequestTimeout)]
    public async Task PlaceOrder_ServerFailure_ShouldThrowHttpRequestExceptionSoTheCallerChecksTheOrder(HttpStatusCode status)
    {
        // 服务端故障 / 超时时请求可能已经落地：必须按传输故障抛出，调用方才会回查订单而不是误记为被拒
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/order", """{"code":"50001","msg":"Service temporarily unavailable","data":[]}""", status);

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        Assert.AreEqual(status, exception.StatusCode);
    }

    [TestMethod]
    public async Task PlaceOrder_ClientError_ShouldBeADefiniteRejection()
    {
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/order", """{"code":"50113","msg":"Invalid Sign","data":[]}""", HttpStatusCode.Unauthorized);

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        StringAssert.Contains(exception.Message, "Invalid Sign");
        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    public async Task PlaceOrder_AcceptedWithoutData_ShouldNotBePresentedAsARejection()
    {
        // code 为 "0" 却没有 data 是协议异常：订单状态未知，不能抛"被拒"形状的异常让调用方记 REJECTED
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/order", OkxTestHost.Data());

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m));

        StringAssert.Contains(exception.Message, "缺少 data");
    }

    [TestMethod]
    public async Task PlaceOrder_AcceptedButReadbackRejected_ShouldNotBePresentedAsARejection()
    {
        // 订单已被受理而回查详情被业务码拒绝（限频等）：若抛"被拒"形状的异常，
        // TradeExecutor 会记 REJECTED 且不再回查，实际已成交的订单就脱离了跟踪
        var host = new OkxTestHost();
        host.On("POST", "/api/v5/trade/order", OkxTestHost.Data("""{"ordId":"1001","clOrdId":"MA1","sCode":"0","sMsg":""}"""));
        host.On("GET", "/api/v5/trade/order", """{"code":"50011","msg":"Too many requests","data":[]}""");

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Buy, OrderType.Market, 0.01m, clientOrderId: "MA1"));

        StringAssert.Contains(exception.Message, "1001");
        Assert.IsInstanceOfType<OkxApiException>(exception.InnerException);
    }

    [TestMethod]
    public async Task GetOrderByClientOrderId_UnknownOrder_ShouldThrowRatherThanReturnNothing()
    {
        // 查不到不能证明没下成：必须抛异常，让调用方按"状态未知"处理
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/trade/order", """{"code":"51603","msg":"Order does not exist","data":[]}""");

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(
            () => host.Client.GetOrderByClientOrderIdAsync("BTCUSDT", "MCabcS"));

        Assert.AreEqual("51603", exception.Code);
    }

    // ---------- 账户配置前置校验（监控启动时） ----------

    [TestMethod]
    public async Task EnsureAccountConfig_FuturesModeNetModeAutoTransfer_ShouldPass()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", OkxTestHost.Data("""{"acctLv":"2","posMode":"net_mode","ctIsoMode":"automatic"}"""));

        await host.Client.EnsureReadyAsync(CancellationToken.None);

        Assert.AreEqual(1, host.CountOf("GET", "/api/v5/account/config"));
    }

    [TestMethod]
    public async Task EnsureAccountConfig_LongShortMode_ShouldTellTheUserToSwitchBeforeAnyOrderIsRejected()
    {
        // 双向持仓账户里 posSide=net 的单会被 OKX 以 51000 逐笔拒绝，错误码看不出是持仓模式的问题
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", OkxTestHost.Data("""{"acctLv":"2","posMode":"long_short_mode"}"""));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => host.Client.EnsureReadyAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "net_mode");
    }

    [TestMethod]
    public async Task EnsureAccountConfig_SpotModeAccount_ShouldRefuseBecausePerpetualsCannotBeTraded()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", OkxTestHost.Data("""{"acctLv":"1","posMode":"net_mode"}"""));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => host.Client.EnsureReadyAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "现货模式");
    }

    [TestMethod]
    [DataRow("3")]
    [DataRow("4")]
    public async Task EnsureAccountConfig_MultiCurrencyOrPortfolioMargin_ShouldRefuseBecauseIsolatedIsNoLongerSupported(string accountLevel)
    {
        // 官方错误码 50072："Isolated margin mode is no longer supported in multi-currency margin mode and portfolio margin mode."
        // 本适配器全部按逐仓下单，这两种账户模式下每一笔单都会被拒
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", OkxTestHost.Data($$"""{"acctLv":"{{accountLevel}}","posMode":"net_mode"}"""));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => host.Client.EnsureReadyAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "50072");
    }

    [TestMethod]
    public async Task EnsureAccountConfig_ManualMarginTransfer_ShouldRefuseBecauseTheAppNeverTransfersMargin()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", OkxTestHost.Data("""{"acctLv":"2","posMode":"net_mode","ctIsoMode":"autonomy"}"""));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => host.Client.EnsureReadyAsync(CancellationToken.None));

        StringAssert.Contains(exception.Message, "automatic");
    }

    [TestMethod]
    public async Task EnsureAccountConfig_ExchangeRejectsTheRequest_ShouldKeepTheExchangeErrorCode()
    {
        // 密钥与环境不匹配等真实原因不能被"账户模式不对"之类的提示盖住
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/config", """{"code":"50101","msg":"APIKey does not match current environment.","data":[]}""");

        var exception = await Assert.ThrowsExactlyAsync<OkxApiException>(
            () => host.Client.EnsureReadyAsync(CancellationToken.None));

        Assert.AreEqual("50101", exception.Code);
    }
}
