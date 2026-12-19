using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 紧急停止服务在多环境并行下的行为：全局停机覆盖全部已配置环境、单个环境故障不挡住其它环境、
/// 平仓只走各环境自己的执行器。
/// </summary>
[TestClass]
public sealed class EmergencyStopServiceTest
{
    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.FuturesTestnet);
    private static readonly TradingEnvironment OkxFutures = new(TradingVenue.Okx, TradingMode.FuturesTestnet);

    private sealed record EnvironmentRig(
        TradingVenueRuntime Runtime,
        Mock<MarketMonitor> Monitor,
        Mock<TradingStrategyService> Strategies,
        Mock<TradeExecutor> Executor,
        Mock<CryptoPortfolioService> Portfolio);

    private static EnvironmentRig CreateRig(
        TradingEnvironment environment,
        bool monitorRunning = false,
        bool monitorStops = true,
        bool strategyQueryFails = false,
        params TradingStrategy[] activeStrategies)
    {
        var data = new Mock<TradingDataService>(environment, NullLogger<TradingDataService>.Instance);
        var client = new Mock<IExchangeClient>();
        client.SetupGet(c => c.IsFutures).Returns(true);
        client.Setup(c => c.GetOpenOrdersAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var monitor = new Mock<MarketMonitor>();
        monitor.SetupGet(m => m.IsRunning).Returns(monitorRunning);
        monitor.Setup(m => m.TryStopAsync()).ReturnsAsync(monitorStops);

        var strategies = new Mock<TradingStrategyService>(data.Object);
        var activeQuery = strategies.Setup(s => s.GetStrategiesByStatusAsync(StrategyStatus.Active, It.IsAny<CancellationToken>()));
        if (strategyQueryFails)
            activeQuery.ThrowsAsync(new InvalidOperationException("db down"));
        else
            activeQuery.ReturnsAsync([.. activeStrategies]);
        strategies
            .Setup(s => s.UpdateStrategyStatusAsync(It.IsAny<string>(), StrategyStatus.Paused, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = new Mock<TradeExecutor>(
            client.Object, null!, data.Object, NullLogger<TradeExecutor>.Instance, null!, null!);
        var portfolio = new Mock<CryptoPortfolioService>(
            null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        var alertCenter = new Mock<IAlertCenterService>();
        var conditionOrders = new ExchangeConditionOrderService(
            strategies.Object, executor.Object, data.Object, client.Object,
            NullLogger<ExchangeConditionOrderService>.Instance);
        var liquidation = new LiquidationRiskEvaluator(
            client.Object, data.Object, alertCenter.Object, NullLogger<LiquidationRiskEvaluator>.Instance);
        var riskAlerts = new RiskAlertEvaluator(
            alertCenter.Object, data.Object, portfolio.Object, liquidation, NullLogger<RiskAlertEvaluator>.Instance);

        var runtime = TradingRuntimeTestKit.CreateRuntime(
            environment,
            exchangeClient: client.Object,
            dataService: data.Object,
            strategies: strategies.Object,
            portfolio: portfolio.Object,
            executor: executor.Object,
            monitor: monitor.Object,
            conditionOrders: conditionOrders,
            riskAlerts: riskAlerts);
        return new EnvironmentRig(runtime, monitor, strategies, executor, portfolio);
    }

    private static EmergencyStopService CreateService(TradingHaltState haltState, params EnvironmentRig[] rigs) =>
        new(
            TradingRuntimeTestKit.CreateRuntimes([.. rigs.Select(rig => rig.Runtime)]).Object,
            haltState,
            NullLogger<EmergencyStopService>.Instance);

    private static TradingStrategy ActiveStrategy(string id, string symbol) =>
        new() { Id = id, Symbol = symbol, Status = StrategyStatus.Active };

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAllPositions_PositionSnapshotFails_ShouldReturnFailureWithoutClosing()
    {
        var rig = CreateRig(new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveSpot));
        rig.Portfolio.Setup(p => p.GetCurrentPositionsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network down"));
        var emergencyStop = CreateService(TradingRuntimeTestKit.CreateHaltState(halted: true, reason: "已停机"), rig);

        var result = await emergencyStop.CloseAllPositionsAsync("测试");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, result.ClosedSymbolCount);
        Assert.HasCount(1, result.Failures);
        StringAssert.Contains(result.Message, "获取持仓失败");
        rig.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task StopStrategies_ShouldPauseEveryConfiguredEnvironment_AndRegisterOneGlobalHalt()
    {
        var binance = CreateRig(BinanceFutures, activeStrategies: [ActiveStrategy("b1", "BTCUSDT")]);
        var okx = CreateRig(OkxFutures, activeStrategies: [ActiveStrategy("o1", "ETHUSDT"), ActiveStrategy("o2", "SOLUSDT")]);
        var haltState = TradingRuntimeTestKit.CreateHaltState();
        var emergencyStop = CreateService(haltState, binance, okx);

        var result = await emergencyStop.StopStrategiesAndOrdersAsync("测试停机");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(3, result.PausedStrategyCount, "停机必须覆盖全部已配置环境的策略");
        Assert.IsTrue(haltState.IsHalted, "停机标记是全局的，只登记一次");
        binance.Strategies.Verify(
            s => s.UpdateStrategyStatusAsync("b1", StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
        okx.Strategies.Verify(
            s => s.UpdateStrategyStatusAsync("o1", StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
        okx.Strategies.Verify(
            s => s.UpdateStrategyStatusAsync("o2", StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task StopStrategies_WhenOneEnvironmentFails_ShouldStillStopTheOthersAndHalt()
    {
        var broken = CreateRig(BinanceFutures, strategyQueryFails: true);
        var healthy = CreateRig(OkxFutures, activeStrategies: [ActiveStrategy("o1", "ETHUSDT")]);
        var haltState = TradingRuntimeTestKit.CreateHaltState();
        var emergencyStop = CreateService(haltState, broken, healthy);

        var result = await emergencyStop.StopStrategiesAndOrdersAsync("测试停机");

        Assert.IsTrue(result.Success, "单个环境故障不能挡住停机");
        Assert.AreEqual(1, result.PausedStrategyCount);
        Assert.IsTrue(haltState.IsHalted, "停机标记始终登记，失败环境由风控拒单兜底");
        StringAssert.Contains(result.Message, "Binance Futures Testnet", "失败环境必须在结果里点名");
        healthy.Strategies.Verify(
            s => s.UpdateStrategyStatusAsync("o1", StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task StopStrategies_WhenAMonitorCannotStop_ShouldAbortBeforePausingAnyEnvironment()
    {
        var stuck = CreateRig(BinanceFutures, monitorRunning: true, monitorStops: false);
        var other = CreateRig(OkxFutures, activeStrategies: [ActiveStrategy("o1", "ETHUSDT")]);
        var haltState = TradingRuntimeTestKit.CreateHaltState();
        var emergencyStop = CreateService(haltState, stuck, other);

        var result = await emergencyStop.StopStrategiesAndOrdersAsync("测试停机");

        Assert.IsFalse(result.Success);
        Assert.IsFalse(haltState.IsHalted, "在途订单可能仍在执行，不能登记停机造成已停止的错觉");
        other.Strategies.Verify(
            s => s.UpdateStrategyStatusAsync(It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAllPositions_ShouldCloseEachEnvironmentThroughItsOwnExecutorOnly()
    {
        var binance = CreateRig(BinanceFutures);
        binance.Portfolio.Setup(p => p.GetCurrentPositionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PositionInfo { Symbol = "BTCUSDT", Quantity = 1m, CurrentPrice = 60000m, IsShort = false }]);
        binance.Executor
            .Setup(e => e.ExecuteEmergencyCloseAsync(
                "BTCUSDT", OrderSide.Sell, 1m, 60000m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TradeResult { Success = true });
        var okx = CreateRig(OkxFutures);
        okx.Portfolio.Setup(p => p.GetCurrentPositionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PositionInfo { Symbol = "ETHUSDT", Quantity = 2m, CurrentPrice = 3000m, IsShort = true }]);
        okx.Executor
            .Setup(e => e.ExecuteEmergencyCloseAsync(
                "ETHUSDT", OrderSide.Buy, 2m, 3000m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TradeResult { Success = true });
        var emergencyStop = CreateService(TradingRuntimeTestKit.CreateHaltState(), binance, okx);

        var result = await emergencyStop.CloseAllPositionsAsync("测试全部平仓");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, result.ClosedSymbolCount);
        binance.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()),
            Times.Once, "Binance 的持仓只能由 Binance 的执行器平");
        okx.Executor.Verify(e => e.ExecuteEmergencyCloseAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()),
            Times.Once, "OKX 的持仓只能由 OKX 的执行器平");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void AffectedEnvironments_ShouldListEveryConfiguredEnvironment()
    {
        var emergencyStop = CreateService(
            TradingRuntimeTestKit.CreateHaltState(), CreateRig(BinanceFutures), CreateRig(OkxFutures));

        CollectionAssert.AreEqual(new[] { BinanceFutures, OkxFutures }, emergencyStop.AffectedEnvironments.ToArray());
    }
}
