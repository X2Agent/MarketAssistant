using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲腿的风控闸门：对冲不适用方向性闸门（单笔 / 总仓位 / 名义敞口 / 资金费护栏），改用独立的对冲名义上限；
/// 资金安全相关的闸门（停机、API 健康、资金充足、回撤与日亏损熔断）照常生效，且对冲腿永不要求逐单确认。
/// </summary>
[TestClass]
public sealed class RiskManagerHedgeTest
{
    private const string Symbol = "BTCUSDT";

    private sealed record Context(
        RiskManager Manager, Mock<TradingDataService> Data, Mock<IExchangeClient> Exchange, ApiHealthMonitor ApiHealth,
        Mock<CryptoPortfolioService> PortfolioService);

    private static RiskConfig OpenConfig() => new()
    {
        MaxSingleOrderPercent = 50,
        MaxDailyTrades = 100,
        MinOrderAmount = 0,
        MaxHedgeNotionalPercent = 30,
        FuturesLeverage = 10,
        RequireConfirmation = false
    };

    private static AccountBalanceSummary Portfolio(decimal usdt = 10_000m) => new()
    {
        TotalValueUSDT = usdt,
        Assets = [new AssetBalance { Asset = "USDT", Free = usdt, Locked = 0m, ValueUSDT = usdt }]
    };

    private static Context CreateContext(
        bool isFutures = true, RiskConfig? config = null, AccountBalanceSummary? portfolio = null,
        TradingHaltState? haltState = null, decimal peakValue = 0m, DailyStats? todayStats = null)
    {
        var exchange = new Mock<IExchangeClient>();
        exchange.SetupGet(client => client.IsFutures).Returns(isFutures);
        exchange.Setup(client => client.GetPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var portfolioService = new Mock<CryptoPortfolioService>(null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        portfolioService
            .Setup(service => service.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(portfolio ?? Portfolio());

        var data = new Mock<TradingDataService>(
            new TradingEnvironment(TradingVenue.Binance, isFutures ? TradingMode.LiveFutures : TradingMode.LiveSpot),
            NullLogger<TradingDataService>.Instance);
        data.Setup(service => service.LoadRiskConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(config ?? OpenConfig());
        data.Setup(service => service.GetTodayStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(todayStats ?? new DailyStats());
        data.Setup(service => service.GetPeakAccountValueAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>())).ReturnsAsync(peakValue);
        data.Setup(service => service.GetOpenPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        data.Setup(service => service.GetStrategyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((TradingStrategy?)null);
        data.Setup(service => service.SaveAccountSnapshotAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var apiHealth = new ApiHealthMonitor();
        var manager = new RiskManager(
            data.Object, portfolioService.Object, exchange.Object,
            haltState ?? TradingRuntimeTestKit.CreateHaltState(),
            apiHealth, NullLogger<RiskManager>.Instance, null, null);
        return new Context(manager, data, exchange, apiHealth, portfolioService);
    }

    private static Task<RiskCheckResult> ValidateLegAsync(
        Context context, decimal notionalUsd = 2_000m, OrderSide side = OrderSide.Sell, decimal existingUsd = 0m) =>
        context.Manager.ValidateHedgeLegAsync(Symbol, side, notionalUsd, existingUsd);

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WithEnoughMarginAndRoom_ShouldPass()
    {
        var result = await ValidateLegAsync(CreateContext());

        Assert.IsTrue(result.Passed, result.Reason);
        Assert.IsFalse(result.NeedsConfirmation);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WhenTradingIsHalted_ShouldReject()
    {
        var context = CreateContext(haltState: TradingRuntimeTestKit.CreateHaltState(halted: true, reason: "极端行情"));

        var result = await ValidateLegAsync(context);

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "紧急停止");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WhenTheApiIsUnhealthy_ShouldReject()
    {
        var config = OpenConfig();
        config.ApiFailureThreshold = 3;
        var context = CreateContext(config: config);
        for (var failure = 0; failure < 3; failure++)
            context.ApiHealth.RecordFailure();

        var result = await ValidateLegAsync(context);

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "连续失败");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_BelowTheMinimumOrderAmount_ShouldReject()
    {
        var config = OpenConfig();
        config.MinOrderAmount = 50;

        var result = await ValidateLegAsync(CreateContext(config: config), notionalUsd: 20m);

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "最小限额");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_ShouldCountTheExistingHedgeNotionalAgainstTheCap()
    {
        var context = CreateContext();

        var withinCap = await ValidateLegAsync(context, notionalUsd: 1_000m, existingUsd: 2_000m);
        var overCap = await ValidateLegAsync(context, notionalUsd: 1_500m, existingUsd: 2_000m);

        Assert.IsTrue(withinCap.Passed, withinCap.Reason);
        Assert.IsFalse(overCap.Passed);
        StringAssert.Contains(overCap.Reason ?? string.Empty, "35.0%");
        StringAssert.Contains(overCap.Reason ?? string.Empty, "已持有 2,000");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WithAZeroCap_ShouldNotLimitTheNotional()
    {
        var config = OpenConfig();
        config.MaxHedgeNotionalPercent = 0;

        // 40000 名义在 10 倍杠杆下占 4000 保证金，仍在 10000 余额之内；上限为 0 表示不限
        var result = await ValidateLegAsync(CreateContext(config: config), notionalUsd: 40_000m);

        Assert.IsTrue(result.Passed, result.Reason);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WhenTheFuturesMarginExceedsTheFreeBalance_ShouldReject()
    {
        var config = OpenConfig();
        config.MaxHedgeNotionalPercent = 0;
        config.FuturesLeverage = 2;

        // 20000 名义 / 2 倍杠杆 = 10000 保证金，超过 5000 可用余额
        var result = await ValidateLegAsync(CreateContext(config: config, portfolio: Portfolio(5_000m)), notionalUsd: 20_000m);

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "保证金");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_ForASpotBuy_ShouldRequireTheFullAmountInFreeUsdt()
    {
        var config = OpenConfig();
        config.MaxHedgeNotionalPercent = 0;
        var context = CreateContext(isFutures: false, config: config, portfolio: Portfolio(1_000m));

        var buy = await ValidateLegAsync(context, notionalUsd: 2_000m, side: OrderSide.Buy);
        var sell = await ValidateLegAsync(context, notionalUsd: 2_000m, side: OrderSide.Sell);

        Assert.IsFalse(buy.Passed);
        StringAssert.Contains(buy.Reason ?? string.Empty, "可用余额");
        Assert.IsTrue(sell.Passed, "现货卖出不占用 USDT");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WithZeroEquity_ShouldReject()
    {
        var result = await ValidateLegAsync(CreateContext(portfolio: Portfolio(0m)));

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "权益");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_ShouldHonourTheDrawdownAndDailyLossBreakers()
    {
        var config = OpenConfig();
        config.MaxDrawdownPercent = 10;
        config.MaxDailyLossPercent = 5;

        // 30 天峰值 12000、当前 10000：回撤 16.7% ≥ 10%
        var drawdown = await ValidateLegAsync(CreateContext(config: config, peakValue: 12_000m));
        // 今日已实现亏损 600 / 10000 = 6% ≥ 5%
        var dailyLoss = await ValidateLegAsync(CreateContext(config: config, todayStats: new DailyStats { TotalPnl = -600m }));

        Assert.IsFalse(drawdown.Passed);
        StringAssert.Contains(drawdown.Reason ?? string.Empty, "回撤");
        Assert.IsFalse(dailyLoss.Passed);
        StringAssert.Contains(dailyLoss.Reason ?? string.Empty, "今日亏损");
    }

    // ---------- 经 ValidateOrderAsync 的对冲腿订单 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForAHedgeStrategyId_ShouldSkipTheDirectionalGatesAndNeverAskForConfirmation()
    {
        var config = OpenConfig();
        config.MaxSingleOrderPercent = 1;
        config.RequireConfirmation = true;
        config.ConfirmationThreshold = 1m;
        var context = CreateContext(config: config);

        // 0.04 BTC × 50000 = 2000 USDT = 20% 权益：远超 1% 的单笔上限，且超过确认阈值
        var hedge = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Sell, 0.04m, 50_000m, OrderType.Market, strategyId: HedgeOrderTag.For("abc"));
        var directional = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Sell, 0.04m, 50_000m, OrderType.Market, strategyId: "manual");

        Assert.IsTrue(hedge.Passed, hedge.Reason);
        Assert.IsFalse(hedge.NeedsConfirmation, "整组已在对冲确认框里批准，逐单不再确认");
        Assert.IsFalse(directional.Passed, "同样的订单作为普通订单必须仍被单笔上限拦住");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForAHedgeStrategyId_ShouldStillObeyTheHedgeLegGates()
    {
        var config = OpenConfig();
        config.MaxHedgeNotionalPercent = 10;
        var context = CreateContext(config: config);

        var result = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Sell, 0.04m, 50_000m, OrderType.Market, strategyId: HedgeOrderTag.For("abc"));

        Assert.IsFalse(result.Passed, "2000 / 10000 = 20% 超过 10% 的对冲上限");
        StringAssert.Contains(result.Reason ?? string.Empty, "对冲");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForAnExitOrderWithAHedgeStrategyId_ShouldTakeTheNormalExitPath()
    {
        var config = OpenConfig();
        config.MaxHedgeNotionalPercent = 1; // 若误走对冲开仓闸门，这笔平仓会被上限拦住
        var context = CreateContext(config: config);

        var result = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Buy, 0.04m, 50_000m, OrderType.Market, strategyId: HedgeOrderTag.For("abc"), isExitOrder: true);

        Assert.IsTrue(result.Passed, result.Reason);
    }

    // ---------- 对冲腿独占 ----------

    private static HedgeGroup LiveGroup() => new()
    {
        Id = "group-1",
        Kind = HedgeKind.FundingSpread,
        BaseAsset = "BTC",
        NotionalUsd = 2_000m,
        OpenedAt = DateTimeOffset.UtcNow,
        State = HedgeState.Open
    };

    private static Context CreateContextWithALiveHedgeGroup()
    {
        var context = CreateContext();
        context.Data
            .Setup(service => service.FindLiveHedgeGroupAsync(Symbol, It.IsAny<CancellationToken>()))
            .ReturnsAsync(LiveGroup());
        return context;
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("strategy-1", false)]
    [DataRow("strategy-1", true)]
    [DataRow(null, false)]
    public async Task ValidateOrder_ForANonHedgeOrderOnASymbolWithALiveHedgeLeg_ShouldReject(string? strategyId, bool isExitOrder)
    {
        var context = CreateContextWithALiveHedgeGroup();

        // 策略出场也拒：单向持仓下它会被执行器当成对冲腿的平仓，悄悄减掉对冲腿
        var result = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Sell, 0.01m, 50_000m, OrderType.Market, strategyId: strategyId, isExitOrder: isExitOrder);

        Assert.IsFalse(result.Passed);
        Assert.IsFalse(result.NeedsConfirmation, "拒绝而不是转人工确认：占用的是对冲仓位，不是金额问题");
        StringAssert.Contains(result.Reason ?? string.Empty, "对冲腿");
        StringAssert.Contains(result.Reason ?? string.Empty, "跨所资金费差 BTC");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForAnotherSymbol_ShouldNotBeBlockedByTheHedgeLegOfThisOne()
    {
        var context = CreateContextWithALiveHedgeGroup();

        var result = await context.Manager.ValidateOrderAsync(
            "ETHUSDT", OrderSide.Buy, 0.1m, 3_000m, OrderType.Market, strategyId: "strategy-1");

        Assert.IsTrue(result.Passed, result.Reason);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForTheHedgeGroupsOwnOrders_ShouldNotBeBlockedByItsOwnLegs()
    {
        var context = CreateContextWithALiveHedgeGroup();

        var open = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Sell, 0.01m, 50_000m, OrderType.Market, strategyId: HedgeOrderTag.For("abc"));
        var close = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Buy, 0.01m, 50_000m, OrderType.Market, strategyId: HedgeOrderTag.For("abc"), isExitOrder: true);

        Assert.IsTrue(open.Passed, open.Reason);
        Assert.IsTrue(close.Passed, close.Reason);
    }

    // ---------- 退出单豁免逐单确认 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateOrder_ForAnExitOrder_ShouldNeverAskForPerOrderConfirmation()
    {
        var config = OpenConfig();
        config.RequireConfirmation = true;
        config.ConfirmationThreshold = 1m;
        var context = CreateContext(config: config);

        // 退出单（止损、对冲平仓与回滚、紧急平仓）必须立即执行：弹框等人确认期间行情在动，
        // 对冲的两条腿并发平仓时还会互相抢同一个确认框，被拒的那条腿就成了孤腿
        var exit = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Buy, 0.04m, 50_000m, OrderType.Market, strategyId: "manual", isExitOrder: true);
        var entry = await context.Manager.ValidateOrderAsync(
            Symbol, OrderSide.Buy, 0.04m, 50_000m, OrderType.Market, strategyId: "manual");

        Assert.IsTrue(exit.Passed, exit.Reason);
        Assert.IsFalse(exit.NeedsConfirmation);
        Assert.IsTrue(entry.NeedsConfirmation, "同样金额的开仓单仍要确认，豁免只给退出单");
    }

    // ---------- 对冲腿风控查询失败：fail-closed ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WhenTheBalanceQueryFails_ShouldRejectSoTheOpenFlowCanRollBack()
    {
        var context = CreateContext();
        context.PortfolioService
            .Setup(service => service.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new HttpRequestException("timeout"));

        // 异常若逃出风控，开仓流程会跳过回滚、把已成交的第一腿遗弃在交易所；变成明确拒绝才会走回滚
        var result = await ValidateLegAsync(context);

        Assert.IsFalse(result.Passed);
        StringAssert.Contains(result.Reason ?? string.Empty, "无法获取账户信息");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateHedgeLeg_WhenTheCallerCancels_ShouldPropagateTheCancellation()
    {
        var context = CreateContext();
        context.PortfolioService
            .Setup(service => service.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => ValidateLegAsync(context));
    }

    // ---------- 条件单的硬闸门 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ValidateConditionOrder_ShouldRejectWhenHaltedOrWhenALiveHedgeLegOccupiesTheSymbol()
    {
        var halted = CreateContext(haltState: TradingRuntimeTestKit.CreateHaltState(halted: true, reason: "极端行情"));
        var occupied = CreateContextWithALiveHedgeGroup();
        var free = CreateContext();

        var haltedResult = await halted.Manager.ValidateConditionOrderAsync(Symbol);
        var occupiedResult = await occupied.Manager.ValidateConditionOrderAsync(Symbol);
        var freeResult = await free.Manager.ValidateConditionOrderAsync(Symbol);

        StringAssert.Contains(haltedResult?.Reason ?? string.Empty, "紧急停止");
        StringAssert.Contains(occupiedResult?.Reason ?? string.Empty, "对冲腿");
        Assert.IsNull(freeResult, "没有停机、也没有对冲腿占用：条件单放行（保护性离场不受逐单确认限制）");
    }
}
