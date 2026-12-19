using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Binance 现货 Demo 与 U 本位合约 Testnet 的真实签名最小冒烟：
/// 账户鉴权/余额 → 可交易对与规则 → 无存量持仓/本 runId 挂单 → post-only 限价买入 → 查询 → 撤单。
/// </summary>
/// <remarks>
/// <para>
/// <b>默认不运行</b>：现货与合约分别读取 BINANCE_SPOT_DEMO_API_KEY / BINANCE_SPOT_DEMO_SECRET
/// 和 BINANCE_FUTURES_TESTNET_API_KEY / BINANCE_FUTURES_TESTNET_SECRET；缺少任一组时对应数据行
/// 标记为 Inconclusive。密钥只来自环境变量，不写入仓库、不输出到测试日志，也不读取本机应用设置。
/// </para>
/// <para>
/// 密钥申请位置：现货 Demo 入口 https://demo.binance.com （当前官方 Demo 入口；REST 端点为
/// https://demo-api.binance.com），合约 Testnet 入口 https://demo-fapi.binance.com。
/// 请只在对应环境的 API 管理入口创建带交易权限的密钥；两套密钥与实盘密钥不通用，
/// 具体 UI 菜单路径可能调整，这里不记录未经核实的路径。
/// </para>
/// <para>
/// 运行（PowerShell，按需只设置一组）：
/// <code>
/// $env:BINANCE_SPOT_DEMO_API_KEY="..."; $env:BINANCE_SPOT_DEMO_SECRET="..."
/// $env:BINANCE_FUTURES_TESTNET_API_KEY="..."; $env:BINANCE_FUTURES_TESTNET_SECRET="..."
/// dotnet test tests/TestMarketAssistant.csproj -c Debug --filter "FullyQualifiedName~BinanceDemoLiveSmokeTest" --logger "console;verbosity=detailed"
/// </code>
/// 测试不会下市价单，也不会平掉已有仓位。唯一订单是远离盘口的最小 post-only 买入限价单；
/// finally 只撤销本 runId 或本次已返回 orderId 的订单。若下单请求已到达交易所但响应丢失，
/// 会按同一个 clientOrderId 在当前挂单中查找并清理；不会凭猜测重发订单。
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Integration")]
public sealed class BinanceDemoLiveSmokeTest
{
    private const string TargetSymbol = "BTCUSDT";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DoNotParallelize]
    [Timeout(300_000)]
    [DataRow(TradingMode.SpotDemo)]
    [DataRow(TradingMode.FuturesTestnet)]
    public async Task Lifecycle_AuthBalanceRulesPostOnlyQueryAndCancel(TradingMode mode)
    {
        var (apiKeyEnv, secretEnv) = EnvironmentNames(mode);
        var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        var secretKey = Environment.GetEnvironmentVariable(secretEnv);
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(secretKey))
            Assert.Inconclusive($"{apiKeyEnv} / {secretEnv} 环境变量未配置，跳过 {mode} 实机冒烟");

        Assert.IsTrue(mode is TradingMode.SpotDemo or TradingMode.FuturesTestnet, "本测试只允许 Demo/Testnet 模式");

        var ct = TestContext.CancellationToken;
        using var services = BuildServiceProvider();
        var httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        using var webSocketService = new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance);
        var credentialStore = new Mock<ITradingCredentialStore>(MockBehavior.Strict);
        credentialStore
            .Setup(store => store.GetCredentials(TradingVenue.Binance, mode))
            .Returns((apiKey, secretKey));

        var factory = new BinanceExchangeClientFactory(
            credentialStore.Object,
            httpClientFactory,
            NullLoggerFactory.Instance,
            webSocketService);

        // 工厂只在上面的白名单分支内调用；测试不构造、也不请求 LiveSpot/LiveFutures。
        var client = factory.Create(mode);
        Assert.AreEqual(mode == TradingMode.FuturesTestnet, client.IsFutures, "客户端现货/合约语义必须与目标模式一致");

        var account = await client.GetAccountInfoAsync(ct);
        Assert.IsTrue(account.CanTrade, "Demo/Testnet 账户必须处于可交易状态");
        var usdt = account.Balances.SingleOrDefault(balance => balance.Asset == "USDT");
        Assert.IsNotNull(usdt, "账户没有 USDT 余额，无法验证 USDT 交易对");
        if (usdt.Free <= 0)
            Assert.Inconclusive("USDT 可用余额为 0；请先在对应 Demo/Testnet 环境领取或划拨测试资产");
        TestContext.WriteLine($"{mode} 鉴权通过；USDT 可用 {usdt.Free}，冻结 {usdt.Locked}");

        if (client is IExchangeReadiness readiness)
            await readiness.EnsureReadyAsync(ct);

        var instruments = client as IExchangeInstruments;
        Assert.IsNotNull(instruments, "Binance 客户端应实现 IExchangeInstruments");
        var tradableSymbols = await instruments.GetTradableSymbolsAsync(ct);
        Assert.IsNotEmpty(tradableSymbols, "当前环境应返回至少一个 USDT 可交易对");
        Assert.IsTrue(
            tradableSymbols.Contains(TargetSymbol, StringComparer.OrdinalIgnoreCase),
            $"{TargetSymbol} 不在当前环境的可交易 USDT 永续/现货列表中，无法继续固定标的冒烟");

        var positions = await client.GetPositionsAsync(TargetSymbol, ct);
        if (positions.Count > 0)
            Assert.Inconclusive($"{mode} 账户已持有 {TargetSymbol} 合约仓位，请先手工平仓；本测试不会市价平仓");

        var runId = Guid.NewGuid().ToString("N")[..8];
        var clientOrderId = $"MAsmoke{runId}L";
        var existingRunOrders = (await client.GetOpenOrdersAsync(TargetSymbol, ct))
            .Where(order => order.ClientOrderId.Contains(runId, StringComparison.Ordinal))
            .ToList();
        Assert.IsEmpty(existingRunOrders, $"下单前发现本 runId 的 {TargetSymbol} 挂单，停止以避免误撤其它订单");

        var rulesProvider = client as IInstrumentRules;
        Assert.IsNotNull(rulesProvider, "Binance 客户端应实现 IInstrumentRules");
        var httpClientName = HttpClientName(mode);
        var filterCache = new ExchangeSymbolFilterCache(httpClientFactory, NullLogger.Instance);
        var filters = await filterCache.GetFiltersAsync(TargetSymbol, httpClientName, ExchangeInfoPath(mode), ct);

        // IInstrumentRules 不暴露 tickSize，MinNotional 缺失时还会回落为 0；下单前必须确认原始字段完整。
        // 特别是现货：不能用价格或数量的经验小数位代替交易所过滤器。
        if (filters?.StepSize is null || filters.TickSize is null ||
            filters.MinQuantity is null || filters.MinNotional is null)
        {
            Assert.Inconclusive(
                $"{mode} {TargetSymbol} 的 stepSize/tickSize/minQty/minNotional 字段不完整或公共规则接口暂不可用；" +
                "已完成鉴权、余额、可交易对与持仓/挂单检查，跳过真实下单，不猜测精度");
        }

        var rules = await rulesProvider.GetInstrumentRulesAsync(TargetSymbol, ct);
        Assert.AreEqual(filters.StepSize.Value, rules.QuantityStep, "IInstrumentRules 必须返回 LOT_SIZE.stepSize");
        Assert.AreEqual(filters.MinQuantity.Value, rules.MinQuantity, "IInstrumentRules 必须返回 LOT_SIZE.minQty");
        Assert.AreEqual(filters.MinNotional.Value, rules.MinNotionalUsd, "IInstrumentRules 必须返回 NOTIONAL/MIN_NOTIONAL");

        var bestBid = await GetBestBidAsync(httpClientFactory, httpClientName, mode, ct);
        var limitPrice = ExchangeSymbolFilterCache.RoundPriceToTick(bestBid * 0.99m, filters.TickSize.Value)
            ?? throw new InvalidOperationException("tickSize 有效时不应无法计算限价");
        if (limitPrice <= 0 || limitPrice >= bestBid)
            Assert.Inconclusive($"{TargetSymbol} 买价 {bestBid} 与 tickSize {filters.TickSize} 无法形成低于买价的有效 post-only 限价");

        // 按限价计算数量，并额外留 1% 名义缓冲，避免取整到 minNotional 边界后因精度或价格口径被拒。
        var targetNotional = rules.MinNotionalUsd * 1.01m;
        var rawQuantity = Math.Max(rules.MinQuantity, targetNotional / limitPrice);
        var quantity = CeilToStep(rawQuantity, rules.QuantityStep);
        var notional = quantity * limitPrice;
        Assert.IsTrue(notional >= rules.MinNotionalUsd, "向上取整后的订单名义必须覆盖 MinNotional");
        if (notional * 1.01m > usdt.Free)
        {
            Assert.Inconclusive(
                $"USDT 可用余额 {usdt.Free} 不足以覆盖最小测试单名义 {notional:F8} 及 1% 缓冲；" +
                "已完成鉴权、余额、可交易对与规则验证，跳过真实下单");
        }

        TestContext.WriteLine(
            $"{TargetSymbol} 最优买价 {bestBid}，post-only 买价 {limitPrice}，数量 {quantity}，" +
            $"名义约 {notional:F8} USDT，MinNotional={rules.MinNotionalUsd}");

        string? placedOrderId = null;
        try
        {
            var placed = await client.PlaceOrderAsync(
                TargetSymbol, OrderSide.Buy, OrderType.PostOnlyLimit,
                quantity, limitPrice, clientOrderId, ct: ct);
            placedOrderId = placed.OrderId;

            Assert.AreEqual("NEW", placed.Status, "远离盘口的 post-only 买单应保持 NEW");
            Assert.AreEqual(mode == TradingMode.SpotDemo ? "LIMIT_MAKER" : "LIMIT", placed.Type);
            Assert.AreEqual(clientOrderId, placed.ClientOrderId);
            Assert.AreEqual(limitPrice, placed.Price);
            Assert.IsGreaterThanOrEqualTo(rules.MinQuantity, placed.RequestedQty, "交易所回读的委托量不得低于最小下单量");
            Assert.IsTrue(placed.RequestedQty * placed.Price >= rules.MinNotionalUsd, "实际委托名义必须覆盖 MinNotional");
            Assert.AreEqual(0m, placed.ExecutedQty, "测试单不应立即成交；若已成交，本测试不会市价卖出/平仓");

            var byClientOrderId = await client.GetOrderByClientOrderIdAsync(TargetSymbol, clientOrderId, ct);
            Assert.AreEqual(placed.OrderId, byClientOrderId.OrderId, "按 clientOrderId 回查必须找到同一笔订单");
            Assert.AreEqual(placed.OrderId, (await client.GetOpenOrdersAsync(TargetSymbol, ct))
                .Single(order => order.OrderId == placed.OrderId).OrderId, "当前挂单列表必须包含本次订单");

            var canceled = await client.CancelOrderAsync(TargetSymbol, placed.OrderId, ct);
            placedOrderId = null;
            Assert.AreEqual("CANCELED", canceled.Status);
            Assert.IsFalse(
                (await client.GetOpenOrdersAsync(TargetSymbol, ct)).Any(order => order.OrderId == placed.OrderId),
                "撤单后不应再出现在当前挂单列表");
            TestContext.WriteLine($"{mode} {TargetSymbol} 订单 {placed.OrderId}：post-only 挂单 → 回查 → 撤单通过");
        }
        finally
        {
            await CleanUpAsync(client, runId, placedOrderId);
        }
    }

    private static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddTestMarketDataHttpClients();
        return services.BuildServiceProvider();
    }

    private static (string ApiKeyEnv, string SecretEnv) EnvironmentNames(TradingMode mode) => mode switch
    {
        TradingMode.SpotDemo => ("BINANCE_SPOT_DEMO_API_KEY", "BINANCE_SPOT_DEMO_SECRET"),
        TradingMode.FuturesTestnet => ("BINANCE_FUTURES_TESTNET_API_KEY", "BINANCE_FUTURES_TESTNET_SECRET"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "只允许 SpotDemo / FuturesTestnet")
    };

    private static string HttpClientName(TradingMode mode) => mode switch
    {
        TradingMode.SpotDemo => "BinanceSpotDemo",
        TradingMode.FuturesTestnet => "BinanceFuturesTestnet",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "只允许 SpotDemo / FuturesTestnet")
    };

    private static string ExchangeInfoPath(TradingMode mode) => mode switch
    {
        TradingMode.SpotDemo => "/api/v3/exchangeInfo",
        TradingMode.FuturesTestnet => "/fapi/v1/exchangeInfo",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "只允许 SpotDemo / FuturesTestnet")
    };

    private static async Task<decimal> GetBestBidAsync(
        IHttpClientFactory httpClientFactory, string httpClientName, TradingMode mode, CancellationToken ct)
    {
        var path = mode == TradingMode.SpotDemo ? "/api/v3/ticker/bookTicker" : "/fapi/v1/ticker/bookTicker";
        using var httpClient = httpClientFactory.CreateClient(httpClientName);
        using var response = await httpClient.GetAsync($"{path}?symbol={TargetSymbol}", ct);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var bid = decimal.Parse(payload.GetProperty("bidPrice").GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
        return bid > 0 ? bid : throw new InvalidOperationException($"{TargetSymbol} best bid 非正数：{bid}");
    }

    private static decimal CeilToStep(decimal value, decimal step)
    {
        var steps = Math.Ceiling(value / step);
        var scale = decimal.GetBits(step)[3] >> 16 & 0xFF;
        return decimal.Round(steps * step, scale, MidpointRounding.AwayFromZero);
    }

    /// <summary>只撤销本次 runId 的挂单；placedOrderId 用于响应丢失以外的已获 ID 订单兜底，绝不按标的全撤。</summary>
    private async Task CleanUpAsync(IExchangeClient client, string runId, string? placedOrderId)
    {
        try
        {
            var orderIds = (await client.GetOpenOrdersAsync(TargetSymbol))
                .Where(order => order.ClientOrderId.Contains(runId, StringComparison.Ordinal)
                                || order.OrderId == placedOrderId)
                .Select(order => order.OrderId)
                .Append(placedOrderId)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var orderId in orderIds)
            {
                try
                {
                    await client.CancelOrderAsync(TargetSymbol, orderId);
                }
                catch (Exception exception)
                {
                    TestContext.WriteLine($"撤销本次订单 {orderId} 失败；若其仍挂着，请到对应 Demo/Testnet 环境手工检查：{exception.Message}");
                }
            }
        }
        catch (Exception exception)
        {
            TestContext.WriteLine($"查询本次 runId={runId} 的挂单失败，请到对应 Demo/Testnet 环境检查 {TargetSymbol}：{exception.Message}");
        }
    }
}
