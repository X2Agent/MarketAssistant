using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 紧急停止 / 全部平仓契约（特征化测试），补充 <see cref="EmergencyStopServiceTest"/> 与
/// DailyStatsAndHaltStateTest 里已有的“拒单分类 / 部分失败汇总”之外的边界：
/// 已停机时可重复执行（不重复登记与告警，但重新核对残余）、监控停不下来时中止、单点失败隔离；
/// 平仓的环境由运行时在构造时固定，不随默认环境变化。
/// 这些是资金安全总闸的行为，场所维度重构前必须先固定。
/// </summary>
[TestClass]
public sealed class EmergencyStopContractTest
{
    private sealed record Rig(
        EmergencyStopService Service,
        TradingHaltState HaltState,
        Mock<ITradingHaltStore> HaltStore,
        Mock<MarketMonitor> Monitor,
        Mock<TradingDataService> Data,
        Mock<TradingStrategyService> Strategies,
        Mock<TradeExecutor> Executor,
        Mock<CryptoPortfolioService> Portfolio,
        Mock<IExchangeClient> Client,
        List<AlertEvent> Alerts);

    private static Rig CreateRig(
        TradingMode mode = TradingMode.FuturesTestnet,
        bool alreadyHalted = false,
        bool monitorRunning = true,
        bool monitorStops = true,
        IReadOnlyList<TradingStrategy>? activeStrategies = null,
        IReadOnlyList<PositionInfo>? positions = null,
        IReadOnlyList<ExchangeOrderResult>? openOrders = null)
    {
        var environment = new TradingEnvironment(TradingVenue.Binance, mode);
        var monitor = new Mock<MarketMonitor>();
        monitor.SetupGet(m => m.IsRunning).Returns(monitorRunning);
        monitor.Setup(m => m.TryStopAsync()).ReturnsAsync(monitorStops);

        var data = new Mock<TradingDataService>(environment, NullLogger<TradingDataService>.Instance);
        var haltStore = new Mock<ITradingHaltStore>();
        haltStore.Setup(s => s.LoadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(alreadyHalted ? (true, "已停机", (DateTime?)null) : (false, string.Empty, (DateTime?)null));
        haltStore.Setup(s => s.HaltAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        haltStore.Setup(s => s.ResumeAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var haltState = new TradingHaltState(haltStore.Object, NullLogger<TradingHaltState>.Instance);

        var strategies = new Mock<TradingStrategyService>(data.Object);
        strategies.Setup(s => s.GetStrategiesByStatusAsync(StrategyStatus.Active, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. activeStrategies ?? []]);
        strategies.Setup(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var client = new Mock<IExchangeClient>();
        client.SetupGet(c => c.IsFutures).Returns(true);
        client.Setup(c => c.GetOpenOrdersAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync([.. openOrders ?? []]);
        client.Setup(c => c.CancelOrderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeOrderResult { Status = "CANCELED" });
        var executor = new Mock<TradeExecutor>(
            client.Object, null!, data.Object, NullLogger<TradeExecutor>.Instance, null!, null!);
        var conditionOrders = new ExchangeConditionOrderService(
            strategies.Object, executor.Object, data.Object, client.Object,
            NullLogger<ExchangeConditionOrderService>.Instance);

        var portfolio = new Mock<CryptoPortfolioService>(
            null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        portfolio.Setup(p => p.GetCurrentPositionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. positions ?? []]);

        var raised = new List<AlertEvent>();
        var alertCenter = new Mock<IAlertCenterService>();
        alertCenter.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => raised.Add(alert))
            .Returns(Task.CompletedTask);
        var liquidation = new LiquidationRiskEvaluator(
            client.Object, data.Object, alertCenter.Object, NullLogger<LiquidationRiskEvaluator>.Instance);
        var riskAlerts = new RiskAlertEvaluator(
            alertCenter.Object, data.Object, portfolio.Object, liquidation, NullLogger<RiskAlertEvaluator>.Instance);

        var runtimes = TradingRuntimeTestKit.CreateRuntimes(TradingRuntimeTestKit.CreateRuntime(
            environment,
            exchangeClient: client.Object,
            dataService: data.Object,
            strategies: strategies.Object,
            portfolio: portfolio.Object,
            executor: executor.Object,
            monitor: monitor.Object,
            conditionOrders: conditionOrders,
            riskAlerts: riskAlerts));
        var service = new EmergencyStopService(runtimes.Object, haltState, NullLogger<EmergencyStopService>.Instance);
        return new Rig(service, haltState, haltStore, monitor, data, strategies, executor, portfolio, client, raised);
    }

    private static PositionInfo Long(string symbol, decimal quantity, decimal price) => new()
    {
        Symbol = symbol,
        Quantity = quantity,
        CurrentPrice = price,
        IsShort = false
    };

    private static PositionInfo Short(string symbol, decimal quantity, decimal price) => new()
    {
        Symbol = symbol,
        Quantity = quantity,
        CurrentPrice = price,
        IsShort = true
    };

    private static void SetupEmergencyClose(Rig rig, Func<string, TradeResult> result)
        => rig.Executor.Setup(e => e.ExecuteEmergencyCloseAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string symbol, OrderSide _, decimal _, decimal _, CancellationToken _) => result(symbol));

    private static void VerifyNoOrderSent(Rig rig) => rig.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
        It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
        It.IsAny<CancellationToken>()), Times.Never);

    // ---------------- 只停机（不平仓） ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Stop_WhenAlreadyHalted_ShouldNotRegisterTheHaltTwiceButStillReverifyTheResidue()
    {
        // 上一次停机可能有环境没处理完（结果会提示「稍后重试」），再次执行不能是空操作：残余策略要重新暂停、监控要重新核对
        var rig = CreateRig(alreadyHalted: true, activeStrategies:
        [
            new TradingStrategy { Id = "left-over", Symbol = "BTCUSDT", Status = StrategyStatus.Active }
        ]);

        var result = await rig.Service.StopStrategiesAndOrdersAsync("再次触发");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, result.PausedStrategyCount);
        StringAssert.Contains(result.Message, "已处于紧急停止状态");
        rig.Monitor.Verify(m => m.TryStopAsync(), Times.Once);
        rig.Strategies.Verify(s => s.UpdateStrategyStatusAsync("left-over", StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
        rig.HaltStore.Verify(s => s.HaltAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never, "停机标记只登记一次");
        Assert.IsEmpty(rig.Alerts, "也不重复发「交易已紧急停止」告警");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Stop_ShouldCancelOnlyThisAppsRestingOrdersAndNeverTouchOthers()
    {
        // 限价单停机后仍可能成交带来新敞口，现货挂单还会锁住基础币让「全部平仓」卖不出；
        // 只撤本应用的普通挂单（MA 前缀）：条件单（MC 前缀）交给对账，用户在交易所手动挂的单不是本应用的，不碰
        var rig = CreateRig(openOrders:
        [
            new ExchangeOrderResult { Symbol = "BTCUSDT", OrderId = "1", ClientOrderId = "MA1111", Type = "LIMIT" },
            new ExchangeOrderResult { Symbol = "ETHUSDT", OrderId = "2", ClientOrderId = "MA2222", Type = "LIMIT" },
            new ExchangeOrderResult { Symbol = "BTCUSDT", OrderId = "4", ClientOrderId = "web_manual", Type = "LIMIT" },
            new ExchangeOrderResult { Symbol = "BTCUSDT", OrderId = "5", ClientOrderId = string.Empty, Type = "LIMIT" }
        ]);

        var result = await rig.Service.StopStrategiesAndOrdersAsync("测试");

        Assert.IsTrue(result.Success);
        StringAssert.Contains(result.Message, "2 笔限价挂单");
        rig.Client.Verify(c => c.CancelOrderAsync("BTCUSDT", "1", It.IsAny<CancellationToken>()), Times.Once);
        rig.Client.Verify(c => c.CancelOrderAsync("ETHUSDT", "2", It.IsAny<CancellationToken>()), Times.Once);
        rig.Client.Verify(c => c.CancelOrderAsync(It.IsAny<string>(), It.IsIn("4", "5"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Stop_WhenCancellingOneRestingOrderFails_ShouldContinueAndReportTheEnvironment()
    {
        var rig = CreateRig(openOrders:
        [
            new ExchangeOrderResult { Symbol = "BTCUSDT", OrderId = "1", ClientOrderId = "MA1111", Type = "LIMIT" },
            new ExchangeOrderResult { Symbol = "ETHUSDT", OrderId = "2", ClientOrderId = "MA2222", Type = "LIMIT" }
        ]);
        rig.Client.Setup(c => c.CancelOrderAsync("BTCUSDT", "1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("timeout"));

        var result = await rig.Service.StopStrategiesAndOrdersAsync("测试");

        Assert.IsTrue(result.Success, "撤单失败不挡住停机本身：停机标记仍登记，风控拒绝新订单");
        Assert.IsTrue(rig.HaltState.IsHalted);
        rig.Client.Verify(c => c.CancelOrderAsync("ETHUSDT", "2", It.IsAny<CancellationToken>()), Times.Once);
        StringAssert.Contains(result.Message, "处理失败");
        StringAssert.Contains(result.Message, "Binance");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Stop_WhenMonitorCannotStop_ShouldAbortWithoutRegisteringHalt()
    {
        var rig = CreateRig(monitorRunning: true, monitorStops: false);

        var result = await rig.Service.StopStrategiesAndOrdersAsync("测试");

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Message, "紧急停止已中止");
        Assert.IsFalse(rig.HaltState.IsHalted, "在途策略任务还在跑时登记停机会造成“以为停了其实还在跑”的错觉");
        rig.HaltStore.Verify(s => s.HaltAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        rig.Strategies.Verify(s => s.UpdateStrategyStatusAsync(
            It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Stop_OneStrategyPauseFails_ShouldStillHaltAndNotifyCritical()
    {
        var rig = CreateRig(activeStrategies:
        [
            new TradingStrategy { Id = "s1", Symbol = "BTCUSDT", Status = StrategyStatus.Active },
            new TradingStrategy { Id = "s2", Symbol = "ETHUSDT", Status = StrategyStatus.Active }
        ]);
        rig.Strategies.Setup(s => s.UpdateStrategyStatusAsync("s1", StrategyStatus.Paused, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database is locked"));

        var result = await rig.Service.StopStrategiesAndOrdersAsync("极端行情");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, result.PausedStrategyCount);
        Assert.IsTrue(rig.HaltState.IsHalted, "单个策略暂停失败不得阻止停机标记登记，失败策略由风控拒单兜底");
        rig.HaltStore.Verify(s => s.HaltAsync("极端行情", It.IsAny<CancellationToken>()), Times.Once);
        var alert = rig.Alerts.Single(a => a.Title == "交易已紧急停止");
        Assert.AreEqual(AlertLevel.Critical, alert.Level);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Resume_ShouldClearHaltButNeverReactivateStrategies()
    {
        var rig = CreateRig(alreadyHalted: true);

        await rig.Service.ResumeAsync();

        Assert.IsFalse(rig.HaltState.IsHalted);
        rig.HaltStore.Verify(s => s.ResumeAsync(It.IsAny<CancellationToken>()), Times.Once);
        rig.Strategies.Verify(s => s.UpdateStrategyStatusAsync(
            It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never,
            "解除停机后策略保持暂停，由用户逐个显式启用，不提供一键全部恢复");
    }

    // ---------------- 全部平仓 ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAll_WhenMonitorCannotStop_ShouldAbortBeforeAnyPositionIsTouched()
    {
        var rig = CreateRig(monitorRunning: true, monitorStops: false, positions: [Long("BTCUSDT", 1m, 100m)]);

        var result = await rig.Service.CloseAllPositionsAsync("测试");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, result.ClosedSymbolCount);
        Assert.AreEqual(0, result.Failures.Count);
        rig.Portfolio.Verify(p => p.GetCurrentPositionsAsync(It.IsAny<CancellationToken>()), Times.Never);
        VerifyNoOrderSent(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAll_ShouldSellLongsBuyShortsAndSkipZeroQuantity()
    {
        var rig = CreateRig(alreadyHalted: true, positions:
        [
            Long("BTCUSDT", 0.5m, 100m),
            Short("ETHUSDT", 2m, 50m),
            Long("XRPUSDT", 0m, 1m)
        ]);
        SetupEmergencyClose(rig, _ => new TradeResult { Success = true });

        var result = await rig.Service.CloseAllPositionsAsync("测试");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, result.ClosedSymbolCount);
        rig.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
            "BTCUSDT", OrderSide.Sell, 0.5m, 100m, It.IsAny<CancellationToken>()), Times.Once);
        rig.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
            "ETHUSDT", OrderSide.Buy, 2m, 50m, It.IsAny<CancellationToken>()), Times.Once);
        rig.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
            "XRPUSDT", It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAll_ThrownExceptionOnOneSymbol_ShouldNotStopTheOthers()
    {
        var rig = CreateRig(alreadyHalted: true, positions:
        [
            Long("BTCUSDT", 1m, 100m),
            Long("ETHUSDT", 1m, 50m),
            Long("SOLUSDT", 1m, 20m)
        ]);
        SetupEmergencyClose(rig, symbol => symbol == "ETHUSDT"
            ? throw new HttpRequestException("connection reset")
            : new TradeResult { Success = true });

        var result = await rig.Service.CloseAllPositionsAsync("测试");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(2, result.ClosedSymbolCount);
        Assert.AreEqual(1, result.Failures.Count);
        // 多个环境并行时失败项以环境名开头，用户才知道该去哪个交易所账户手动处理
        StringAssert.StartsWith(result.Failures[0], "Binance");
        StringAssert.EndsWith(result.Failures[0], "ETHUSDT: connection reset");
        StringAssert.Contains(result.Message, "请手动处理");
    }
}
