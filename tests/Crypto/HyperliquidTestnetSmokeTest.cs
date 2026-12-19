using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Hyperliquid 测试网实机冒烟：用真实签名请求走完
/// "保存凭证（校验 Agent 批准与账户模式）→ 限价单 → 撤单 → 市价开仓 → 持仓口径 → 止损 / 止盈触发单 → 撤触发单 → 平仓"，
/// 把桩 HTTP 测试无法证明的协议细节一次验完（设计稿 §4 标 ⚠ 的各项）。
/// </summary>
/// <remarks>
/// <para>
/// <b>默认不运行</b>：未设置下列环境变量时标记为 Inconclusive（与其他需要外部密钥的实机测试同一约定）。
/// 私钥只来自环境变量，不写入仓库、不进日志。
/// </para>
/// <para>
/// <b>只会发往测试网</b>：客户端按 <see cref="TradingMode.FuturesTestnet"/> 构建，地址固定为测试网端点。
/// 准备（一次性）：用自己的钱包在测试网网页领取测试币（测试网水龙头要求同一地址主网有过存款），
/// 在测试网网页的 API 页面生成并批准一个<b>命名 Agent 钱包</b>，把它的私钥填进环境变量。
/// </para>
/// <para>
/// 运行（PowerShell）：
/// <code>
/// $env:HL_TESTNET_ACCOUNT_ADDRESS="0x主账户地址"; $env:HL_TESTNET_AGENT_PRIVATE_KEY="0xAgent私钥"
/// dotnet test tests/TestMarketAssistant.csproj -c Debug --filter FullyQualifiedName~HyperliquidTestnetSmokeTest --logger "console;verbosity=detailed"
/// </code>
/// 前提：账户是标准模式（非统一账户 / 组合保证金），被测标的当前无持仓。
/// 每笔按约 30 美元名义、用当时的中间价换算成币数：高于 Hyperliquid 10 美元的最小订单价值，
/// 限价单挂在市价下方 10% 后仍高于它（币价变动后写死的币数会掉到下限以下，被交易所拒单）。
/// 测试结束（含失败）会撤销本次挂单并平掉本次持仓。
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Integration")]
public sealed class HyperliquidTestnetSmokeTest
{
    private const int LeverageUsed = 3;

    /// <summary>每笔测试单的目标名义金额（美元）。</summary>
    private const decimal TargetNotionalUsd = 30m;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DoNotParallelize] // 两个标的共用同一个测试网账户与 Agent 签名者：HL 的 nonce 按签名者记录，并行发单有撞号风险，输出也会交错难读
    [Timeout(300_000)]
    [DataRow("BTCUSDT")]
    [DataRow("ETHUSDT")]
    public async Task Lifecycle_LimitCancelOpenProtectClose(string symbol)
    {
        var accountAddress = Environment.GetEnvironmentVariable("HL_TESTNET_ACCOUNT_ADDRESS");
        var agentPrivateKey = Environment.GetEnvironmentVariable("HL_TESTNET_AGENT_PRIVATE_KEY");
        if (string.IsNullOrEmpty(accountAddress) || string.IsNullOrEmpty(agentPrivateKey))
            Assert.Inconclusive("HL_TESTNET_ACCOUNT_ADDRESS / HL_TESTNET_AGENT_PRIVATE_KEY 环境变量未配置，跳过 Hyperliquid 测试网实机冒烟");

        var ct = TestContext.CancellationToken;
        using var directory = new TemporaryDirectory();
        var (client, markets) = await CreateTestnetClientAsync(directory, accountAddress, agentPrivateKey, ct);
        var runId = Guid.NewGuid().ToString("N")[..8];

        var market = await markets.ResolveAsync(symbol, reduceOnly: false, ct);
        var quantity = market.RoundQuantity(TargetNotionalUsd / market.ReferencePrice);
        TestContext.WriteLine($"{symbol} 中间价 {market.ReferencePrice}，测试数量 {quantity} 币（约 {quantity * market.ReferencePrice:F2} 美元）");

        if ((await client.GetPositionsAsync(symbol, ct)).Count > 0)
            Assert.Inconclusive($"测试网账户已持有 {symbol}，请先手工平仓再运行冒烟测试（避免把已有持仓当作本次结果）");

        try
        {
            await VerifyAccountAndLeverageAsync(client, symbol, ct);
            await VerifyLimitOrderAndCancelAsync(client, symbol, quantity, market.ReferencePrice * 0.9m, runId, ct);
            await OpenAndVerifyPositionAsync(client, symbol, quantity, runId, ct);
            await VerifyProtectiveOrdersAsync(client, symbol, market.ReferencePrice * 0.9m, market.ReferencePrice * 1.1m, runId, ct);
            await CloseAndVerifyFlatAsync(client, symbol, runId, ct);
        }
        finally
        {
            await CleanUpAsync(client, symbol, runId);
        }
    }

    /// <summary>
    /// 与生产一致的装配：真实凭证存储（保存时会向测试网校验 Agent 批准与账户模式）、真实 HTTP 管道、
    /// 临时数据库里的 cloid 映射表。
    /// </summary>
    private static async Task<(HyperliquidExchangeClient Client, HyperliquidMarkets Markets)> CreateTestnetClientAsync(
        TemporaryDirectory directory, string accountAddress, string agentPrivateKey, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddTestMarketDataHttpClients();
        var httpClientFactory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();

        var credentialStore = new HyperliquidCredentialStore(
            new InMemorySecureSettingsStore(), httpClientFactory, NullLoggerFactory.Instance);
        await credentialStore.SaveAsync(TradingMode.FuturesTestnet, accountAddress, agentPrivateKey, ct);

        var sdkClient = HyperliquidSdk.CreateClient(
            HyperliquidSdk.EnvironmentOf(TradingMode.FuturesTestnet),
            httpClientFactory.CreateClient(HyperliquidSdk.HttpClientName),
            NullLoggerFactory.Instance);
        var markets = new HyperliquidMarkets(
            sdkClient,
            new BinanceMarketDataService(httpClientFactory, NullLogger<BinanceMarketDataService>.Instance, new MemoryCache(new MemoryCacheOptions())),
            verifyAgainstBinance: false);
        var schema = new TradingSchemaInitializer(NullLogger.Instance, Path.Combine(directory.Path, "trading.db"));
        var clientOrderIds = new HyperliquidClientOrderIds(
            async token =>
            {
                await schema.EnsureSchemaInitializedAsync();
                return await schema.CreateConnectionAsync(token);
            },
            TradingEnvironmentKeys.HyperliquidFuturesTestnet);

        return (new HyperliquidExchangeClient(sdkClient, TradingMode.FuturesTestnet, credentialStore, markets, clientOrderIds), markets);
    }

    private async Task VerifyAccountAndLeverageAsync(HyperliquidExchangeClient client, string symbol, CancellationToken ct)
    {
        var account = await client.GetAccountInfoAsync(ct);
        Assert.IsTrue(account.CanTrade, "账户必须是标准模式");
        var usdt = account.Balances.Single();
        Assert.AreEqual("USDT", usdt.Asset);
        if (usdt.Free <= 0)
            Assert.Inconclusive("测试网账户没有可用余额，请先在测试网网页领取测试币");

        TestContext.WriteLine($"可用 {usdt.Free}（USDC 按 1:1 记为 USDT），冻结 {usdt.Locked}");

        await client.SetLeverageAsync(symbol, LeverageUsed, ct);
        TestContext.WriteLine($"{symbol} 杠杆已设为 {LeverageUsed}x（逐仓）");
    }

    private async Task VerifyLimitOrderAndCancelAsync(
        HyperliquidExchangeClient client, string symbol, decimal quantity, decimal limitPrice, string runId, CancellationToken ct)
    {
        // 只做 Maker（Alo）且价格在市价下方 10%：只会挂着，不会成交
        var clientOrderId = $"MAsmoke{runId}L";
        var placed = await client.PlaceOrderAsync(
            symbol, OrderSide.Buy, OrderType.PostOnlyLimit, quantity, limitPrice, clientOrderId, ct: ct);

        Assert.AreEqual("NEW", placed.Status, "挂着未成交的限价单应是 NEW");
        Assert.AreEqual("LIMIT", placed.Type);
        Assert.AreEqual(clientOrderId, placed.ClientOrderId, "cloid 必须能映射回客户订单号");

        var byClientId = await client.GetOrderByClientOrderIdAsync(symbol, clientOrderId, ct);
        Assert.AreEqual(placed.OrderId, byClientId.OrderId, "按 cloid 回查必须找到同一笔单");

        var listed = (await client.GetOpenOrdersAsync(symbol, ct)).Single(order => order.OrderId == placed.OrderId);
        Assert.AreEqual(clientOrderId, listed.ClientOrderId, "挂单列表必须返回 cloid（frontendOpenOrders 是否带 cloid 在这里验证）");

        var canceled = await client.CancelOrderAsync(symbol, placed.OrderId, ct);
        Assert.AreEqual("CANCELED", canceled.Status);
        Assert.IsFalse(
            (await client.GetOpenOrdersAsync(symbol, ct)).Any(order => order.OrderId == placed.OrderId),
            "撤单后不应再出现在挂单列表");
        TestContext.WriteLine($"限价单 {placed.OrderId}：挂单 → cloid 回查 → 撤单 通过");
    }

    private async Task OpenAndVerifyPositionAsync(
        HyperliquidExchangeClient client, string symbol, decimal quantity, string runId, CancellationToken ct)
    {
        var placed = await client.PlaceOrderAsync(
            symbol, OrderSide.Buy, OrderType.Market, quantity, clientOrderId: $"MAsmoke{runId}O", ct: ct);
        var opened = await WaitForAsync(
            () => client.GetOrderAsync(symbol, placed.OrderId, ct), order => order.Status == "FILLED", "市价单成交");

        Assert.IsTrue(opened.ExecutedQty > 0, "IOC 带价格带的市价单应当成交（若被拒，核对 0.3% 价带在测试网薄盘口下是否太窄）");
        Assert.IsTrue(opened.AveragePrice > 0, "成交均价应大于 0（来自 userFills）");
        Assert.AreEqual("USDT", opened.CommissionAsset);
        Assert.IsTrue(opened.FillCommission > 0, "手续费应大于 0");
        TestContext.WriteLine($"市价开仓成交 {opened.ExecutedQty} @ {opened.AveragePrice}，手续费 {opened.FillCommission} {opened.CommissionAsset}");

        var position = (await client.GetPositionsAsync(symbol, ct)).Single();
        Assert.AreEqual(symbol, position.Symbol);
        Assert.AreEqual("BOTH", position.PositionSide);
        Assert.AreEqual(opened.ExecutedQty, position.PositionAmt, "持仓数量必须是币数且带符号（多头为正）");
        Assert.AreEqual("isolated", position.MarginType);
        Assert.AreEqual((decimal)LeverageUsed, position.Leverage);
        Assert.IsTrue(position.EntryPrice > 0 && position.MarkPrice > 0, "开仓均价与标记价应大于 0");
        Assert.IsTrue(position.LiquidationPrice > 0, "逐仓持仓应带强平价（风控的强平距离依赖它）");
        TestContext.WriteLine(
            $"持仓 {position.PositionAmt} 币，均价 {position.EntryPrice}，标记价 {position.MarkPrice}，强平价 {position.LiquidationPrice}");
    }

    private async Task VerifyProtectiveOrdersAsync(
        HyperliquidExchangeClient client, string symbol, decimal stopPrice, decimal takeProfitPrice,
        string runId, CancellationToken ct)
    {
        var position = (await client.GetPositionsAsync(symbol, ct)).Single();
        var stopClientId = $"MCsmoke{runId}S";
        var takeProfitClientId = $"MCsmoke{runId}T";

        // ⚠ 触发市价单的 p 字段语义与触发方向在此实测：止损触发价在现价下方、止盈在上方，卖出只减仓
        var stop = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.StopMarket, position.PositionAmt,
            clientOrderId: stopClientId, reduceOnly: true, stopPrice: stopPrice, ct: ct);
        var takeProfit = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.TakeProfitMarket, position.PositionAmt,
            clientOrderId: takeProfitClientId, reduceOnly: true, stopPrice: takeProfitPrice, ct: ct);

        Assert.AreEqual("NEW", stop.Status, "未触发的触发单应是 NEW");
        Assert.AreEqual("STOP_MARKET", stop.Type);
        Assert.AreEqual(stopClientId, stop.ClientOrderId);
        Assert.AreEqual("NEW", takeProfit.Status);
        Assert.AreEqual("TAKE_PROFIT_MARKET", takeProfit.Type);
        Assert.AreEqual(takeProfitClientId, takeProfit.ClientOrderId);

        var protective = (await client.GetOpenOrdersAsync(symbol, ct)).Where(order => order.IsConditional).ToList();
        Assert.HasCount(2, protective, "挂单列表应同时包含止损与止盈两张触发单");
        Assert.IsTrue(protective.All(order => order.ClientOrderId.StartsWith("MCsmoke", StringComparison.Ordinal)), "触发单的 cloid 必须映射回客户订单号");

        foreach (var order in new[] { stop, takeProfit })
        {
            var canceled = await client.CancelOrderAsync(symbol, order.OrderId, ct);
            Assert.AreEqual("CANCELED", canceled.Status, $"触发单 {order.OrderId} 撤销后状态应是 CANCELED");
        }

        Assert.IsFalse((await client.GetOpenOrdersAsync(symbol, ct)).Any(order => order.IsConditional), "撤销后不应再有触发单");
        TestContext.WriteLine($"止损 {stop.OrderId} / 止盈 {takeProfit.OrderId}：挂单 → 列表 → 撤单 通过");
    }

    private async Task CloseAndVerifyFlatAsync(
        HyperliquidExchangeClient client, string symbol, string runId, CancellationToken ct)
    {
        var position = (await client.GetPositionsAsync(symbol, ct)).Single();
        var closed = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.Market, position.PositionAmt, clientOrderId: $"MAsmoke{runId}C", reduceOnly: true, ct: ct);
        await WaitForAsync(
            () => client.GetOrderAsync(symbol, closed.OrderId, ct), order => order.Status == "FILLED", "平仓单成交");

        Assert.AreEqual(0, (await client.GetPositionsAsync(symbol, ct)).Count, "reduceOnly 平仓后应无持仓");
        TestContext.WriteLine("reduceOnly 平仓后持仓归零");
    }

    /// <summary>
    /// 清理本次产生的挂单与持仓。失败只记录，不覆盖原始断言失败——测试结果以前面的断言为准，
    /// 但会提示到测试网网页手工检查。
    /// </summary>
    private async Task CleanUpAsync(HyperliquidExchangeClient client, string symbol, string runId)
    {
        try
        {
            foreach (var order in (await client.GetOpenOrdersAsync(symbol)).Where(order => order.ClientOrderId.Contains(runId)))
                await client.CancelOrderAsync(symbol, order.OrderId);

            foreach (var position in await client.GetPositionsAsync(symbol))
            {
                await client.PlaceOrderAsync(
                    symbol,
                    position.PositionAmt > 0 ? OrderSide.Sell : OrderSide.Buy,
                    OrderType.Market,
                    Math.Abs(position.PositionAmt),
                    reduceOnly: true);
            }
        }
        catch (Exception exception)
        {
            TestContext.WriteLine($"清理失败，请到 Hyperliquid 测试网网页手工检查 {symbol} 的挂单与持仓：{exception.Message}");
        }
    }

    /// <summary>订单状态在交易所侧推进有延迟：每秒查一次，最多等 10 秒。</summary>
    private static async Task<ExchangeOrderResult> WaitForAsync(
        Func<Task<ExchangeOrderResult>> query, Func<ExchangeOrderResult, bool> done, string description)
    {
        ExchangeOrderResult latest = null!;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            latest = await query();
            if (done(latest))
                return latest;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        Assert.Fail($"等待「{description}」超时，最后状态 {latest.Status}");
        return latest;
    }
}
