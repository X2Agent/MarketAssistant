using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 待完成订单状态同步（特征化测试）：交易所状态 → 本地账本 / 成交事件 / 告警 / 部分成交撤余量，
/// 以及按交易对隔离失败、节流与账户快照刷新。重构交易环境与接入新交易所前先固定当前行为。
/// </summary>
[TestClass]
public sealed class OrderStateSyncServiceTest
{
    private OrderLedgerFixture? _ledger;

    [TestCleanup]
    public void Cleanup() => _ledger?.Dispose();

    private sealed record Rig(
        OrderStateSyncService Service,
        Mock<IExchangeClient> Client,
        Mock<TradingDataService> Data,
        Mock<CryptoPortfolioService> Portfolio,
        List<AlertEvent> Alerts,
        OrderLedgerFixture Ledger);

    private Rig CreateRig(int limitOrderTimeoutSeconds = 0)
    {
        var client = new Mock<IExchangeClient>();
        var data = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        data.Setup(d => d.LoadRiskConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RiskConfig { LimitOrderTimeoutSeconds = limitOrderTimeoutSeconds });
        _ledger = new OrderLedgerFixture(data);

        var portfolio = new Mock<CryptoPortfolioService>(
            null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        portfolio.Setup(p => p.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new AccountBalanceSummary());

        var raised = new List<AlertEvent>();
        var alerts = new Mock<IAlertCenterService>();
        alerts.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => raised.Add(alert))
            .Returns(Task.CompletedTask);

        var service = new OrderStateSyncService(
            client.Object, data.Object, portfolio.Object, alerts.Object, NullLogger<OrderStateSyncService>.Instance);
        return new Rig(service, client, data, portfolio, raised, _ledger);
    }

    private static ExchangeOrderResult Order(string symbol, string orderId, string status, decimal executedQty = 0m) => new()
    {
        Symbol = symbol,
        OrderId = orderId,
        Status = status,
        RequestedQty = 1m,
        ExecutedQty = executedQty,
        AveragePrice = executedQty > 0 ? 100m : 0m
    };

    private static void SetupOrder(Rig rig, string symbol, string orderId, string status, decimal executedQty = 0m)
        => rig.Client.Setup(c => c.GetOrderAsync(symbol, orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Order(symbol, orderId, status, executedQty));

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FilledOnExchange_ShouldReconcileLedgerAndRaiseFilledEventOnce()
    {
        var rig = CreateRig();
        await rig.Ledger.SavePendingRecordAsync();
        SetupOrder(rig, "BTCUSDT", "1001", "FILLED", executedQty: 1m);
        var filled = new List<TradeRecord>();
        rig.Service.TradeRecordFilled += filled.Add;

        var updated = await rig.Service.SyncPendingOrdersAsync(force: true);

        Assert.AreEqual(1, updated);
        Assert.AreEqual(1, filled.Count);
        Assert.AreEqual(TradeRecordStatus.Filled, filled[0].Status);
        Assert.AreEqual(0, (await rig.Ledger.Records.GetUnsettledTradeRecordsAsync()).Count);
        Assert.AreEqual(1m, (await rig.Ledger.Positions.GetOpenPositionsAsync("BTCUSDT")).Sum(p => p.RemainingQuantity),
            "成交必须回写持仓账本");

        // 已是终态：再次同步不会重复通知
        await rig.Service.SyncPendingOrdersAsync(force: true);
        Assert.AreEqual(1, filled.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecordWithoutExchangeOrderId_ShouldBeQueriedByClientOrderId()
    {
        var rig = CreateRig();
        var record = await rig.Ledger.SavePendingRecordAsync(exchangeOrderId: 0);
        rig.Client.Setup(c => c.GetOrderByClientOrderIdAsync("BTCUSDT", record.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Order("BTCUSDT", "2002", "NEW"));

        await rig.Service.SyncPendingOrdersAsync(force: true);

        rig.Client.Verify(c => c.GetOrderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var persisted = (await rig.Ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(2002L, persisted.ExchangeOrderId, "下单响应丢失的记录，要靠幂等 ID 回查补回订单号");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task QueryFailureOnOneSymbol_ShouldNotBlockOtherSymbols()
    {
        var rig = CreateRig();
        await rig.Ledger.SavePendingRecordAsync("BTCUSDT", 1001);
        await rig.Ledger.SavePendingRecordAsync("ETHUSDT", 1002);
        rig.Client.Setup(c => c.GetOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("交易所繁忙"));
        SetupOrder(rig, "ETHUSDT", "1002", "FILLED", executedQty: 1m);

        var updated = await rig.Service.SyncPendingOrdersAsync(force: true);

        Assert.AreEqual(1, updated);
        var unsettled = await rig.Ledger.Records.GetUnsettledTradeRecordsAsync();
        Assert.AreEqual("BTCUSDT", unsettled.Single().Symbol, "失败的交易对保持待同步，下一轮重试");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FirstPartialFill_ShouldWarnExactlyOnce()
    {
        var rig = CreateRig();
        await rig.Ledger.SavePendingRecordAsync();
        SetupOrder(rig, "BTCUSDT", "1001", "PARTIALLY_FILLED", executedQty: 0.4m);

        await rig.Service.SyncPendingOrdersAsync(force: true);
        await rig.Service.SyncPendingOrdersAsync(force: true);

        var warnings = rig.Alerts.Where(a => a.Title == "订单部分成交").ToList();
        Assert.AreEqual(1, warnings.Count, "“触发≠完成”只在首次进入部分成交时提示一次");
        Assert.AreEqual(AlertLevel.Warning, warnings[0].Level);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PartialFillPastTimeout_ShouldCancelRemainderOfStrategyLimitOrdersOnly()
    {
        var rig = CreateRig(limitOrderTimeoutSeconds: 120);
        await rig.Ledger.SavePendingRecordAsync("BTCUSDT", 1001, strategyId: "s1", age: TimeSpan.FromMinutes(10));
        await rig.Ledger.SavePendingRecordAsync("ETHUSDT", 1002, strategyId: "manual", age: TimeSpan.FromMinutes(10));
        SetupOrder(rig, "BTCUSDT", "1001", "PARTIALLY_FILLED", executedQty: 0.4m);
        SetupOrder(rig, "ETHUSDT", "1002", "PARTIALLY_FILLED", executedQty: 0.4m);
        rig.Client.Setup(c => c.CancelOrderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeOrderResult { Status = "CANCELED" });

        await rig.Service.SyncPendingOrdersAsync(force: true);

        rig.Client.Verify(c => c.CancelOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()), Times.Once);
        rig.Client.Verify(c => c.CancelOrderAsync("ETHUSDT", It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "手动单由用户自己决策，不自动撤余量");
        Assert.AreEqual(1, rig.Alerts.Count(a => a.Title == "部分成交超时已撤余量"));
        var strategyRecord = (await rig.Ledger.Records.GetUnsettledTradeRecordsAsync("BTCUSDT")).Single();
        Assert.AreEqual(TradeRecordStatus.PartiallyFilled, strategyRecord.Status,
            "撤余量后不改记录状态，等待交易所最终状态回填");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PartialFillWithinTimeout_ShouldKeepRemainderWorking()
    {
        var rig = CreateRig(limitOrderTimeoutSeconds: 120);
        await rig.Ledger.SavePendingRecordAsync("BTCUSDT", 1001, strategyId: "s1");
        SetupOrder(rig, "BTCUSDT", "1001", "PARTIALLY_FILLED", executedQty: 0.4m);

        await rig.Service.SyncPendingOrdersAsync(force: true);

        rig.Client.Verify(c => c.CancelOrderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TimeoutDisabled_ShouldNeverCancelPartialFillRemainder()
    {
        var rig = CreateRig(limitOrderTimeoutSeconds: 0);
        await rig.Ledger.SavePendingRecordAsync("BTCUSDT", 1001, strategyId: "s1", age: TimeSpan.FromMinutes(10));
        SetupOrder(rig, "BTCUSDT", "1001", "PARTIALLY_FILLED", executedQty: 0.4m);

        await rig.Service.SyncPendingOrdersAsync(force: true);

        rig.Client.Verify(c => c.CancelOrderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task WithinThrottleInterval_ShouldSkipUnlessForced()
    {
        var rig = CreateRig();
        await rig.Ledger.SavePendingRecordAsync();
        SetupOrder(rig, "BTCUSDT", "1001", "NEW");

        await rig.Service.SyncPendingOrdersAsync();
        var skipped = await rig.Service.SyncPendingOrdersAsync();

        Assert.AreEqual(0, skipped);
        rig.Client.Verify(c => c.GetOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()), Times.Once);

        await rig.Service.SyncPendingOrdersAsync(force: true);
        rig.Client.Verify(c => c.GetOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AccountSnapshot_ShouldRefreshAtMostOncePerInterval()
    {
        var rig = CreateRig();
        rig.Portfolio.Setup(p => p.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new AccountBalanceSummary { TotalValueUSDT = 1000m });

        await rig.Service.SyncPendingOrdersAsync(force: true);
        await rig.Service.SyncPendingOrdersAsync(force: true);

        rig.Data.Verify(d => d.SaveAccountSnapshotAsync(1000m, It.IsAny<CancellationToken>()), Times.Once,
            "回撤熔断的峰值数据靠订单同步周期保持新鲜，但不能每次同步都写快照");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AccountSnapshotFailure_ShouldNotBlockOrderSync()
    {
        var rig = CreateRig();
        await rig.Ledger.SavePendingRecordAsync();
        SetupOrder(rig, "BTCUSDT", "1001", "FILLED", executedQty: 1m);
        rig.Portfolio.Setup(p => p.GetAccountBalanceSummaryAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new HttpRequestException("balance endpoint down"));

        var updated = await rig.Service.SyncPendingOrdersAsync(force: true);

        Assert.AreEqual(1, updated);
        Assert.AreEqual(0, (await rig.Ledger.Records.GetUnsettledTradeRecordsAsync()).Count);
    }
}
