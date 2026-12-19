using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// OKX 模拟盘（Demo Trading）实机冒烟：用真实签名请求走完
/// "账户配置 → 限价单 → 撤单 → 市价开仓 → 持仓数量单位 → 止损 / 止盈条件单 → 撤条件单 → 平仓"，
/// 把桩 HTTP 测试无法证明的东西（真实协议、真实合约规格、真实账户模式、服务器时间偏差）一次验完。
/// </summary>
/// <remarks>
/// <para>
/// <b>默认不运行</b>：未设置下列环境变量时标记为 Inconclusive（与其他需要外部密钥的实机测试同一约定）。
/// 密钥只来自环境变量，不写入仓库、不进日志。请在 OKX「模拟交易」里单独创建模拟盘 API Key（带「交易」权限），
/// 它与实盘 Key 互不通用。
/// </para>
/// <para>
/// <b>只会发往模拟盘</b>：客户端按 <see cref="TradingMode.FuturesTestnet"/> 构建，每个请求都带 <c>x-simulated-trading: 1</c>；
/// 误填实盘 Key 时 OKX 会以 50101 拒绝，不会动真钱。
/// </para>
/// <para>
/// 运行（PowerShell）：
/// <code>
/// $env:OKX_DEMO_API_KEY="..."; $env:OKX_DEMO_SECRET_KEY="..."; $env:OKX_DEMO_PASSPHRASE="..."
/// dotnet test tests/TestMarketAssistant.csproj -c Debug --filter FullyQualifiedName~OkxDemoLiveSmokeTest --logger "console;verbosity=detailed"
/// </code>
/// 前提：模拟盘账户是「合约模式」（跨币种 / 组合保证金不支持逐仓）、持仓模式为买卖（net_mode）、合约逐仓为自动划转，被测标的当前无持仓。
/// 用最小下单量（BTC 0.0001 币、DOGE 10 币），测试结束（含失败）会撤销本次挂单并平掉本次持仓。
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Integration")]
public sealed class OkxDemoLiveSmokeTest
{
    private const int LeverageUsed = 3;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(300_000)]
    [DataRow("BTCUSDT", "0.0001", 1)]
    [DataRow("DOGEUSDT", "10", 5)]
    public async Task Lifecycle_LimitCancelOpenProtectCloseWithCoinQuantities(string symbol, string coinQuantity, int priceDecimals)
    {
        var apiKey = Environment.GetEnvironmentVariable("OKX_DEMO_API_KEY");
        var secretKey = Environment.GetEnvironmentVariable("OKX_DEMO_SECRET_KEY");
        var passphrase = Environment.GetEnvironmentVariable("OKX_DEMO_PASSPHRASE");
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(secretKey) || string.IsNullOrEmpty(passphrase))
            Assert.Inconclusive("OKX_DEMO_API_KEY / OKX_DEMO_SECRET_KEY / OKX_DEMO_PASSPHRASE 环境变量未配置，跳过 OKX 模拟盘实机冒烟");

        var ct = TestContext.CancellationToken;
        var client = CreateSimulatedClient(apiKey, secretKey, passphrase, out var httpClientFactory);
        var quantity = decimal.Parse(coinQuantity, CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var instrumentId = $"{symbol[..^4]}-USDT-SWAP";

        Assert.IsTrue(client.IsSimulated, "冒烟测试只允许在模拟盘运行");

        // 账户配置不对时这里就会给出明确提示（合约模式 / 买卖模式 / 逐仓自动划转），无需继续
        await client.EnsureReadyAsync(ct);

        var last = await GetLastPriceAsync(httpClientFactory, instrumentId, ct);
        TestContext.WriteLine($"{instrumentId} 最新价 {last}，测试数量 {quantity} 币");

        if ((await client.GetPositionsAsync(symbol, ct)).Count > 0)
            Assert.Inconclusive($"模拟盘账户已持有 {symbol}，请先手工平仓再运行冒烟测试（避免把已有持仓当作本次结果）");

        try
        {
            await VerifyAccountAndLeverageAsync(client, symbol, ct);
            await VerifyLimitOrderAndCancelAsync(client, symbol, quantity, Math.Round(last * 0.9m, priceDecimals), runId, ct);
            await OpenAndVerifyPositionUnitAsync(client, symbol, quantity, runId, ct);
            await VerifyProtectiveOrdersAsync(
                client, symbol, quantity,
                stopPrice: Math.Round(last * 0.9m, priceDecimals),
                takeProfitPrice: Math.Round(last * 1.1m, priceDecimals),
                runId, ct);
            await CloseAndVerifyFlatAsync(client, symbol, quantity, runId, ct);
        }
        finally
        {
            await CleanUpAsync(client, symbol, runId);
        }
    }

    /// <summary>用环境变量里的密钥构建模拟盘客户端；HTTP 管道与生产注册完全一致（含弹性策略与两个命名客户端）。</summary>
    internal static OkxExchangeClient CreateSimulatedClient(
        string apiKey, string secretKey, string passphrase, out IHttpClientFactory httpClientFactory)
    {
        var store = new Mock<ITradingCredentialStore>();
        store.Setup(s => s.GetCredentials(TradingVenue.Okx, TradingMode.FuturesTestnet))
            .Returns((apiKey, OkxAuthService.CombineSecret(secretKey, passphrase)));

        var services = new ServiceCollection();
        services.AddTestMarketDataHttpClients();
        httpClientFactory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();

        var factory = new OkxExchangeClientFactory(
            store.Object,
            httpClientFactory,
            new OkxClient(httpClientFactory),
            new MemoryCache(new MemoryCacheOptions()),
            NullLoggerFactory.Instance);
        return (OkxExchangeClient)factory.Create(TradingMode.FuturesTestnet);
    }

    private async Task VerifyAccountAndLeverageAsync(OkxExchangeClient client, string symbol, CancellationToken ct)
    {
        var account = await client.GetAccountInfoAsync(ct);
        var usdt = account.Balances.SingleOrDefault(balance => balance.Asset == "USDT");
        Assert.IsNotNull(usdt, "模拟盘账户没有 USDT 余额，无法用 USDT 本位合约冒烟");
        Assert.IsTrue(usdt.Free > 0, $"USDT 可用余额应大于 0，实际 {usdt.Free}");
        TestContext.WriteLine($"USDT 可用 {usdt.Free}，冻结 {usdt.Locked}");

        await client.SetLeverageAsync(symbol, LeverageUsed, ct);
        TestContext.WriteLine($"{symbol} 杠杆已设为 {LeverageUsed}x（逐仓）");
    }

    private async Task VerifyLimitOrderAndCancelAsync(
        OkxExchangeClient client, string symbol, decimal quantity, decimal limitPrice, string runId, CancellationToken ct)
    {
        // post_only 且价格在市价下方 10%：只会挂着，不会成交
        var clientOrderId = $"MAsmoke{runId}L";
        var placed = await client.PlaceOrderAsync(
            symbol, OrderSide.Buy, OrderType.PostOnlyLimit, quantity, limitPrice, clientOrderId, ct: ct);

        Assert.AreEqual("NEW", placed.Status, "挂着未成交的限价单应是 NEW");
        Assert.AreEqual("LIMIT_MAKER", placed.Type);
        Assert.AreEqual(clientOrderId, placed.ClientOrderId);
        Assert.AreEqual(limitPrice, placed.Price);
        Assert.AreEqual(quantity, placed.RequestedQty, "委托量必须按币数回读（OKX 原始口径是张）");

        var byClientId = await client.GetOrderByClientOrderIdAsync(symbol, clientOrderId, ct);
        Assert.AreEqual(placed.OrderId, byClientId.OrderId, "按客户订单 ID 回查必须找到同一笔单");

        var listed = (await client.GetOpenOrdersAsync(symbol, ct)).Single(order => order.OrderId == placed.OrderId);
        Assert.AreEqual(quantity, listed.RequestedQty, "挂单列表里的数量也必须是币数");

        var canceled = await client.CancelOrderAsync(symbol, placed.OrderId, ct);
        Assert.AreEqual("CANCELED", canceled.Status);
        Assert.IsFalse(
            (await client.GetOpenOrdersAsync(symbol, ct)).Any(order => order.OrderId == placed.OrderId),
            "撤单后不应再出现在挂单列表");
        TestContext.WriteLine($"限价单 {placed.OrderId}：挂单 → 回查 → 撤单 通过");
    }

    private async Task OpenAndVerifyPositionUnitAsync(
        OkxExchangeClient client, string symbol, decimal quantity, string runId, CancellationToken ct)
    {
        var placed = await client.PlaceOrderAsync(
            symbol, OrderSide.Buy, OrderType.Market, quantity, clientOrderId: $"MAsmoke{runId}O", ct: ct);
        var opened = await WaitForAsync(
            () => client.GetOrderAsync(symbol, placed.OrderId, ct), order => order.Status == "FILLED", "市价单成交");

        Assert.AreEqual(quantity, opened.ExecutedQty, "成交量必须按币数回读");
        Assert.IsTrue(opened.AveragePrice > 0, "成交均价应大于 0");
        TestContext.WriteLine($"市价开仓成交 {opened.ExecutedQty} @ {opened.AveragePrice}，手续费 {opened.FillCommission} {opened.CommissionAsset}");

        var position = (await client.GetPositionsAsync(symbol, ct)).Single();
        Assert.AreEqual(symbol, position.Symbol);
        Assert.AreEqual(
            quantity, position.PositionAmt,
            "持仓数量必须是币数（OKX 的 pos 是张：BTC 0.01 张 = 0.0001 币，DOGE 0.01 张 = 10 币）");
        Assert.AreEqual("isolated", position.MarginType);
        Assert.AreEqual((decimal)LeverageUsed, position.Leverage);
        Assert.IsTrue(position.EntryPrice > 0 && position.MarkPrice > 0, "开仓均价与标记价应大于 0");
        Assert.IsTrue(position.LiquidationPrice > 0, "逐仓持仓应带强平价（风控的强平距离依赖它）");
        TestContext.WriteLine(
            $"持仓 {position.PositionAmt} 币，均价 {position.EntryPrice}，标记价 {position.MarkPrice}，强平价 {position.LiquidationPrice}");
    }

    private async Task VerifyProtectiveOrdersAsync(
        OkxExchangeClient client, string symbol, decimal quantity, decimal stopPrice, decimal takeProfitPrice,
        string runId, CancellationToken ct)
    {
        var stopClientId = $"MCsmoke{runId}S";
        var takeProfitClientId = $"MCsmoke{runId}T";

        var stop = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.StopMarket, quantity,
            clientOrderId: stopClientId, reduceOnly: true, stopPrice: stopPrice, ct: ct);
        var takeProfit = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.TakeProfitMarket, quantity,
            clientOrderId: takeProfitClientId, reduceOnly: true, stopPrice: takeProfitPrice, ct: ct);

        Assert.IsTrue(stop.OrderId.StartsWith('-') && takeProfit.OrderId.StartsWith('-'), "条件单的本地订单 ID 应是 -algoId");
        Assert.AreEqual("NEW", stop.Status);
        Assert.AreEqual("STOP_MARKET", stop.Type);
        Assert.AreEqual(stopPrice, stop.StopPrice);
        Assert.AreEqual(quantity, stop.RequestedQty, "条件单数量必须按币数回读");
        Assert.AreEqual(stopClientId, stop.ClientOrderId);
        Assert.AreEqual("NEW", takeProfit.Status);
        Assert.AreEqual("TAKE_PROFIT_MARKET", takeProfit.Type);
        Assert.AreEqual(takeProfitPrice, takeProfit.StopPrice);
        Assert.AreEqual(takeProfitClientId, takeProfit.ClientOrderId);

        var protective = (await client.GetOpenOrdersAsync(symbol, ct)).Where(order => order.IsConditional).ToList();
        Assert.HasCount(2, protective, "挂单列表应同时包含止损与止盈两张条件单");
        Assert.IsTrue(protective.All(order => order.RequestedQty == quantity), "挂单列表里的条件单数量也必须是币数");

        foreach (var order in new[] { stop, takeProfit })
        {
            var canceled = await client.CancelOrderAsync(symbol, order.OrderId, ct);
            Assert.AreEqual("CANCELED", canceled.Status, $"条件单 {order.OrderId} 撤销后状态应是 CANCELED");
        }

        Assert.IsFalse(
            (await client.GetOpenOrdersAsync(symbol, ct)).Any(order => order.IsConditional),
            "撤销后不应再有条件单");
        TestContext.WriteLine($"止损 {stop.OrderId} / 止盈 {takeProfit.OrderId}：挂单 → 列表 → 撤单 通过");
    }

    private async Task CloseAndVerifyFlatAsync(
        OkxExchangeClient client, string symbol, decimal quantity, string runId, CancellationToken ct)
    {
        var closed = await client.PlaceOrderAsync(
            symbol, OrderSide.Sell, OrderType.Market, quantity, clientOrderId: $"MAsmoke{runId}C", reduceOnly: true, ct: ct);
        await WaitForAsync(
            () => client.GetOrderAsync(symbol, closed.OrderId, ct), order => order.Status == "FILLED", "平仓单成交");

        Assert.AreEqual(0, (await client.GetPositionsAsync(symbol, ct)).Count, "reduceOnly 平仓后应无持仓");
        TestContext.WriteLine("reduceOnly 平仓后持仓归零");
    }

    /// <summary>
    /// 清理本次产生的挂单与持仓。失败只记录，不覆盖原始断言失败——测试结果以前面的断言为准，
    /// 但会提示到 OKX 模拟盘手工检查。
    /// </summary>
    private async Task CleanUpAsync(OkxExchangeClient client, string symbol, string runId)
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
            TestContext.WriteLine($"清理失败，请到 OKX 模拟盘手工检查 {symbol} 的挂单与持仓：{exception.Message}");
        }
    }

    private static async Task<decimal> GetLastPriceAsync(
        IHttpClientFactory httpClientFactory, string instrumentId, CancellationToken ct)
    {
        using var httpClient = httpClientFactory.CreateClient("Okx");
        var ticker = await httpClient.GetFromJsonAsync<JsonElement>($"api/v5/market/ticker?instId={instrumentId}", ct);
        return decimal.Parse(
            ticker.GetProperty("data")[0].GetProperty("last").GetString()!, CultureInfo.InvariantCulture);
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
