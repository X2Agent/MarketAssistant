using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 策略限价单超时撤单（特征化测试）：只撤“策略下的、仍挂着的”限价/只做 Maker 单；
/// 手动单、紧急平仓单、条件单腿、市价单一律不碰；单笔失败不影响其余。
/// 时间窗口取真实的量级（默认 120 秒超时 vs 分钟级挂单），依赖读回的 CreatedAt 按 UTC 往返；
/// 读成本地时间时这些用例在非 UTC 时区会失败（见 <see cref="TradingTimestampRoundTripTest"/>）。
/// </summary>
[TestClass]
public sealed class PendingOrderTimeoutServiceTest
{
    /// <summary><see cref="RiskConfig.LimitOrderTimeoutSeconds"/> 的默认值。</summary>
    private const int DefaultTimeoutSeconds = 120;
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(10);

    private OrderLedgerFixture? _ledger;
    private PendingOrderTimeoutService? _service;

    [TestCleanup]
    public void Cleanup()
    {
        _service?.Dispose();
        _ledger?.Dispose();
    }

    private sealed record Rig(
        PendingOrderTimeoutService Service,
        Mock<IExchangeClient> Client,
        List<AlertEvent> Alerts,
        OrderLedgerFixture Ledger);

    private Rig CreateRig(int timeoutSeconds)
    {
        var client = new Mock<IExchangeClient>();
        var data = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        data.Setup(d => d.LoadRiskConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RiskConfig { LimitOrderTimeoutSeconds = timeoutSeconds });
        _ledger = new OrderLedgerFixture(data);

        var raised = new List<AlertEvent>();
        var alerts = new Mock<IAlertCenterService>();
        alerts.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => raised.Add(alert))
            .Returns(Task.CompletedTask);

        _service = new PendingOrderTimeoutService(
            client.Object, data.Object, alerts.Object, NullLogger<PendingOrderTimeoutService>.Instance);
        return new Rig(_service, client, raised, _ledger);
    }

    private static ExchangeOrderResult Order(string orderId, string status) => new()
    {
        Symbol = "BTCUSDT",
        OrderId = orderId,
        Status = status,
        RequestedQty = 1m
    };

    private static void SetupStatus(Rig rig, string orderId, string status)
        => rig.Client.Setup(c => c.GetOrderAsync("BTCUSDT", orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Order(orderId, status));

    private static void SetupCancel(Rig rig, string orderId)
        => rig.Client.Setup(c => c.CancelOrderAsync("BTCUSDT", orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Order(orderId, "CANCELED"));

    private static void VerifyNothingQueried(Rig rig) => rig.Client.Verify(c => c.GetOrderAsync(
        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TimeoutDisabled_ShouldNeverScan()
    {
        var rig = CreateRig(timeoutSeconds: 0);
        await rig.Ledger.SavePendingRecordAsync(strategyId: "s1", age: Stale);

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(0, cancelled);
        VerifyNothingQueried(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(OrderType.Limit, "NEW")]
    [DataRow(OrderType.PostOnlyLimit, "NEW")]
    [DataRow(OrderType.Limit, "PARTIALLY_FILLED")]
    public async Task ExpiredStrategyOrderStillWorking_ShouldCancelReconcileAndAlert(OrderType orderType, string workingStatus)
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(strategyId: "s1", orderType: orderType, age: Stale);
        SetupStatus(rig, "1001", workingStatus);
        SetupCancel(rig, "1001");

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(1, cancelled);
        rig.Client.Verify(c => c.CancelOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()), Times.Once);
        var persisted = (await rig.Ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.Cancelled, persisted.Status);
        Assert.AreEqual(0, (await rig.Ledger.Records.GetUnsettledTradeRecordsAsync()).Count);
        var alert = rig.Alerts.Single();
        Assert.AreEqual("限价单超时已撤单", alert.Title);
        Assert.AreEqual(AlertLevel.Warning, alert.Level);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task OrderYoungerThanTimeout_ShouldBeLeftAlone()
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(strategyId: "s1", age: TimeSpan.FromSeconds(10));

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(0, cancelled);
        VerifyNothingQueried(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ManualEmergencyConditionLegAndMarketOrders_ShouldNeverBeCancelled()
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(exchangeOrderId: 1, strategyId: "manual", age: Stale);
        await rig.Ledger.SavePendingRecordAsync(
            exchangeOrderId: 2, strategyId: EmergencyStopService.EmergencyCloseStrategyId, age: Stale);
        await rig.Ledger.SavePendingRecordAsync(
            exchangeOrderId: 3, strategyId: "s1", orderType: OrderType.StopMarket, age: Stale);
        await rig.Ledger.SavePendingRecordAsync(
            exchangeOrderId: 4, strategyId: "s1", orderType: OrderType.Market, age: Stale);

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(0, cancelled, "条件单腿的保护语义必须常驻，手动单与紧急平仓单由用户自己决策");
        VerifyNothingQueried(rig);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("FILLED")]
    [DataRow("CANCELED")]
    [DataRow("EXPIRED")]
    [DataRow("REJECTED")]
    public async Task OrderNoLongerWorking_ShouldBeLeftToReconciliation(string exchangeStatus)
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(strategyId: "s1", age: Stale);
        SetupStatus(rig, "1001", exchangeStatus);

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(0, cancelled);
        rig.Client.Verify(c => c.CancelOrderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task OneFailingOrder_ShouldNotBlockTheOthers()
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(exchangeOrderId: 1001, strategyId: "s1", age: Stale);
        await rig.Ledger.SavePendingRecordAsync(exchangeOrderId: 1002, strategyId: "s1", age: Stale);
        rig.Client.Setup(c => c.GetOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("交易所繁忙"));
        SetupStatus(rig, "1002", "NEW");
        SetupCancel(rig, "1002");

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(1, cancelled);
        var unsettled = await rig.Ledger.Records.GetUnsettledTradeRecordsAsync();
        Assert.AreEqual(1001L, unsettled.Single().ExchangeOrderId, "失败的订单留在待同步队列，下个扫描周期自然重试");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CancelRejectedByExchange_ShouldKeepOrderPendingAndSkipAlert()
    {
        var rig = CreateRig(DefaultTimeoutSeconds);
        await rig.Ledger.SavePendingRecordAsync(strategyId: "s1", age: Stale);
        SetupStatus(rig, "1001", "NEW");
        rig.Client.Setup(c => c.CancelOrderAsync("BTCUSDT", "1001", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("撤单失败"));

        var cancelled = await rig.Service.ScanAsync();

        Assert.AreEqual(0, cancelled);
        Assert.AreEqual(0, rig.Alerts.Count, "没撤成就不能告诉用户“已撤销”");
        Assert.AreEqual(1, (await rig.Ledger.Records.GetUnsettledTradeRecordsAsync()).Count);
    }
}
