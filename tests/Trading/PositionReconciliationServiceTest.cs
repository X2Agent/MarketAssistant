using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 持仓对账（特征化测试）：以交易所为真相校准本地账本——什么时候“不动手”，什么时候写库、写什么、
/// 怎样与下单串行化，以及告警失败与写库失败各自如何收场。
/// 写库一侧经 <see cref="TradingDataService.ReconcileOpenPositionAsync"/>（virtual 供测试替换），
/// 因此这里只验证“以什么参数调用了它”，不触达真实数据库。
/// </summary>
[TestClass]
public sealed class PositionReconciliationServiceTest
{
    private const string Symbol = "BTCUSDT";
    private TradeExecutor? _executor;

    [TestCleanup]
    public void Cleanup() => _executor?.Dispose();

    private sealed record Rig(
        PositionReconciliationService Service,
        Mock<IExchangeClient> Client,
        Mock<TradingDataService> Data,
        Mock<IAlertCenterService> AlertCenter,
        List<AlertEvent> Alerts);

    private Rig CreateRig(bool futures, IReadOnlyList<Position> localPositions, bool hasUnsettledOrders = false)
    {
        var client = new Mock<IExchangeClient>();
        client.SetupGet(c => c.IsFutures).Returns(futures);

        var data = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        data.Setup(d => d.GetOpenPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? symbol, CancellationToken _) =>
                localPositions.Where(p => symbol == null || p.Symbol == symbol).ToList());
        List<TradeRecord> unsettled = hasUnsettledOrders
            ? [new TradeRecord { Symbol = Symbol, Status = TradeRecordStatus.Pending }]
            : [];
        data.Setup(d => d.GetUnsettledTradeRecordsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unsettled);
        data.Setup(d => d.ReconcileOpenPositionAsync(
                It.IsAny<string>(), It.IsAny<PositionSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var risk = new Mock<RiskManager>(null!, null!, null!, null!, null!, NullLogger<RiskManager>.Instance, null!, null!);
        _executor = new TradeExecutor(client.Object, risk.Object, data.Object, NullLogger<TradeExecutor>.Instance);

        var raised = new List<AlertEvent>();
        var alerts = new Mock<IAlertCenterService>();
        alerts.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => raised.Add(alert))
            .Returns(Task.CompletedTask);

        var service = new PositionReconciliationService(
            client.Object, data.Object, _executor, alerts.Object, NullLogger<PositionReconciliationService>.Instance);
        return new Rig(service, client, data, alerts, raised);
    }

    private static Position Local(string symbol, decimal quantity, PositionSide side = PositionSide.Long) => new()
    {
        Symbol = symbol,
        Side = side,
        Quantity = quantity
    };

    private static ExchangePosition Exchange(string symbol, decimal amount, decimal entryPrice = 100m) => new()
    {
        Symbol = symbol,
        PositionAmt = amount,
        EntryPrice = entryPrice
    };

    private static ExchangeAccountInfo Account(string asset, decimal free, decimal locked = 0m) => new()
    {
        CanTrade = true,
        Balances = [new ExchangeBalance { Asset = asset, Free = free, Locked = locked }]
    };

    private static void SetupPositions(Rig rig, string? symbol, params ExchangePosition[] positions)
        => rig.Client.Setup(c => c.GetPositionsAsync(symbol, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. positions]);

    private static void VerifyCorrection(
        Rig rig, PositionSide side, decimal targetQuantity, decimal entryPrice, Times times, string symbol = Symbol)
        => rig.Data.Verify(d => d.ReconcileOpenPositionAsync(
            symbol, side, targetQuantity, entryPrice, It.IsAny<CancellationToken>()), times);

    private static void VerifyNothingWritten(Rig rig)
        => rig.Data.Verify(d => d.ReconcileOpenPositionAsync(
            It.IsAny<string>(), It.IsAny<PositionSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
            It.IsAny<CancellationToken>()), Times.Never);

    // ---------------- 合约：不动手 ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_WithinTolerance_ShouldNotRecheckOrCorrect()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 1.003m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "0.5% 以内的偏差视为交易所精度差异，不写库");
        rig.Client.Verify(c => c.GetPositionsAsync(Symbol, It.IsAny<CancellationToken>()), Times.Never);
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_ShortPositionShouldMatchNegativeExchangeAmount()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 2m, PositionSide.Short)]);
        SetupPositions(rig, null, Exchange(Symbol, -2m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        rig.Client.Verify(c => c.GetPositionsAsync(Symbol, It.IsAny<CancellationToken>()), Times.Never);
        VerifyNothingWritten(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_BothSidesFlat_ShouldDoNothing()
    {
        var rig = CreateRig(futures: true, []);
        SetupPositions(rig, null, Exchange(Symbol, 0m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_DriftWithUnsettledOrders_ShouldDeferUntilOrdersSettle()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)], hasUnsettledOrders: true);
        SetupPositions(rig, null, Exchange(Symbol, 2m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "有未完成订单时本地账本随时会变，漂移判定必须推迟");
        rig.Client.Verify(c => c.GetPositionsAsync(Symbol, It.IsAny<CancellationToken>()), Times.Never);
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_DriftThatVanishesOnRecheck_ShouldNotBeCorrected()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, 1m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "批量读与锁内复核之间夹着新成交时，复核一致就不能覆盖账本");
        rig.Client.Verify(c => c.GetPositionsAsync(Symbol, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ConcurrentRun_ShouldReturnImmediatelyWithoutQueryingAgain()
    {
        var rig = CreateRig(futures: true, []);
        var release = new TaskCompletionSource<List<ExchangePosition>>();
        rig.Client.Setup(c => c.GetPositionsAsync(null, It.IsAny<CancellationToken>())).Returns(release.Task);

        var first = rig.Service.ReconcileAsync();
        var second = await rig.Service.ReconcileAsync();
        release.SetResult([]);
        await first;

        Assert.AreEqual(0, second);
        rig.Client.Verify(c => c.GetPositionsAsync(null, It.IsAny<CancellationToken>()), Times.Once,
            "并发修正同一标的会互相覆盖，所以同一时刻只允许一次对账");
    }

    // ---------------- 合约：写库 ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_DriftPersistingOnRecheck_ShouldWriteExchangeQuantityAndAlertOnce()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, 2m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected);
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 2m, entryPrice: 100m, Times.Once());
        var alert = rig.Alerts.Single();
        Assert.AreEqual("持仓已按交易所校准", alert.Title);
        Assert.AreEqual(AlertLevel.Warning, alert.Level);
        Assert.AreEqual(Symbol, alert.Symbol);
        StringAssert.Contains(alert.Content, "多头持仓已按交易所校准");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_ShortDrift_ShouldWriteShortSideWithAbsoluteQuantity()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m, PositionSide.Short)]);
        SetupPositions(rig, null, Exchange(Symbol, -2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, -2m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected);
        VerifyCorrection(rig, PositionSide.Short, targetQuantity: 2m, entryPrice: 100m, Times.Once());
        StringAssert.Contains(rig.Alerts.Single().Content, "空头持仓已按交易所校准");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_PositionClosedOnExchange_ShouldZeroOutLocalLedgerAndKeepLocalEntryPrice()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 0m));
        SetupPositions(rig, Symbol);

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected, "用户在币安 App 手动平仓后，本地账本必须跟着清零，否则风控会按虚高持仓放行超卖");
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 0m, entryPrice: 0m, Times.Once());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_MultipleExchangeRowsOnOneSide_ShouldUseQuantityWeightedEntryPrice()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        ExchangePosition[] rows = [Exchange(Symbol, 1m, entryPrice: 100m), Exchange(Symbol, 3m, entryPrice: 200m)];
        SetupPositions(rig, null, rows);
        SetupPositions(rig, Symbol, rows);

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected);
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 4m, entryPrice: 175m, Times.Once());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_OnlyTheDriftedSideIsWritten()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m), Local(Symbol, 1m, PositionSide.Short)]);
        ExchangePosition[] rows = [Exchange(Symbol, 2m), Exchange(Symbol, -1m)];
        SetupPositions(rig, null, rows);
        SetupPositions(rig, Symbol, rows);

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected);
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 2m, entryPrice: 100m, Times.Once());
        rig.Data.Verify(d => d.ReconcileOpenPositionAsync(
            It.IsAny<string>(), PositionSide.Short, It.IsAny<decimal>(), It.IsAny<decimal>(),
            It.IsAny<CancellationToken>()), Times.Never, "吻合的一侧不能被顺手覆盖");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_WriteHappensInsideTheSymbolExecutionGate()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, 2m));
        var gate = _executor!.GetExecutionGate(Symbol);
        var gateCountDuringWrite = -1;
        rig.Data.Setup(d => d.ReconcileOpenPositionAsync(
                It.IsAny<string>(), It.IsAny<PositionSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => gateCountDuringWrite = gate.CurrentCount)
            .Returns(Task.CompletedTask);

        await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, gateCountDuringWrite,
            "与交易落库互斥：不持有该标的执行锁就写，会在“读到旧快照 → 交易落库 → 覆盖回旧值”的竞态下清掉新成交");
        Assert.AreEqual(1, gate.CurrentCount, "写完必须释放，否则该标的后续所有交易被永久阻塞");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_AlertFailure_ShouldNotUndoOrFailTheCorrection()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, 2m));
        rig.AlertCenter.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("通知通道故障"));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected, "告警只是事后提示，上报失败不能影响已完成的对账");
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 2m, entryPrice: 100m, Times.Once());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Futures_WriteFailure_ShouldPropagateWithoutAlertAndAllowNextRun()
    {
        var rig = CreateRig(futures: true, [Local(Symbol, 1m)]);
        SetupPositions(rig, null, Exchange(Symbol, 2m));
        SetupPositions(rig, Symbol, Exchange(Symbol, 2m));
        rig.Data.Setup(d => d.ReconcileOpenPositionAsync(
                It.IsAny<string>(), It.IsAny<PositionSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("数据库不可用"));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => rig.Service.ReconcileAsync());
        Assert.AreEqual(0, rig.Alerts.Count, "没写成就不能告诉用户“已校准”");

        rig.Data.Setup(d => d.ReconcileOpenPositionAsync(
                It.IsAny<string>(), It.IsAny<PositionSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected, "失败后对账闸门与标的执行锁都已释放，下一轮可以重试");
        Assert.AreEqual(1, rig.Alerts.Count);
    }

    // ---------------- 现货：不动手 ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_WithoutLocalPositions_ShouldNotQueryExchange()
    {
        var rig = CreateRig(futures: false, []);

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Never);
        VerifyNothingWritten(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ExchangeHoldsMoreThanLedger_ShouldNeverFabricateStrategyPosition()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 0.5m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.8m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "余额里可能有用户自己买的币，多出来的部分不能算进策略仓位");
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_BalanceIncludesLockedAmount()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.4m, locked: 0.6m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "挂单冻结的数量仍属于持仓，不能当成缺口");
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ShortfallWithinTolerance_ShouldBeIgnored()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.997m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ShortfallWithUnsettledOrders_ShouldDeferUntilOrdersSettle()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)], hasUnsettledOrders: true);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.5m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Once,
            "有未完成订单时跳过，不进入锁内复核（复核会再拉一次账户）");
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ShortfallThatVanishesOnRecheck_ShouldNotBeCorrected()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)]);
        rig.Client.SetupSequence(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.5m))
            .ReturnsAsync(Account("BTC", free: 1m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected);
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        VerifyNothingWritten(rig);
        Assert.AreEqual(0, rig.Alerts.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ShortfallAcrossSymbolsOfSameAsset_ShouldAlertButNeverCorrect()
    {
        var rig = CreateRig(futures: false, [Local("BTCUSDT", 0.5m), Local("BTCUSDC", 0.5m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.4m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(0, corrected, "同一币种分布在多个交易对时无法归属差额，只提示不修正");
        var alert = rig.Alerts.Single();
        Assert.AreEqual(AlertLevel.Warning, alert.Level);
        StringAssert.Contains(alert.Content, "跨交易对库存不足");
        rig.Client.Verify(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten(rig);
    }

    // ---------------- 现货：写库 ----------------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_ShortfallPersistingOnRecheck_ShouldWriteBalanceAndAlertOnce()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("BTC", free: 0.5m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected, "外部卖出 / 条件单成交后，本地账本要降到交易所余额，否则风控放行超卖");
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 0.5m, entryPrice: 0m, Times.Once());
        var alert = rig.Alerts.Single();
        Assert.AreEqual("持仓已按交易所校准", alert.Title);
        StringAssert.Contains(alert.Content, "现货持仓已按交易所余额校准");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Spot_BaseAssetMissingFromBalances_ShouldZeroOutLocalLedger()
    {
        var rig = CreateRig(futures: false, [Local(Symbol, 1m)]);
        rig.Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Account("ETH", free: 3m));

        var corrected = await rig.Service.ReconcileAsync();

        Assert.AreEqual(1, corrected);
        VerifyCorrection(rig, PositionSide.Long, targetQuantity: 0m, entryPrice: 0m, Times.Once());
    }
}
