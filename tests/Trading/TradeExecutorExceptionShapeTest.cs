using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 下单异常“形状”契约（特征化测试）。
/// TradeExecutor 只把“不带内层异常的 FriendlyException”当作交易所明确拒单（记 REJECTED，不回查）；
/// 其余任何异常都视为结果不确定，按同一 clientOrderId 回查收敛，绝不重发。
/// 把超时误判成拒单会造成“订单其实落地却被重发”的重复下单，所以任何交易所适配器都必须遵守这条边界。
/// </summary>
[TestClass]
public sealed class TradeExecutorExceptionShapeTest
{
    private const string Symbol = "BTCUSDT";
    private OrderLedgerFixture? _ledger;

    [TestCleanup]
    public void Cleanup() => _ledger?.Dispose();

    private static Mock<IExchangeClient> CreateClient(Exception placeOrderFailure)
    {
        var client = new Mock<IExchangeClient>();
        client.SetupGet(c => c.IsFutures).Returns(false);
        client.Setup(c => c.PlaceOrderAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<OrderType>(), It.IsAny<decimal>(),
                It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<decimal?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(placeOrderFailure);
        return client;
    }

    private TradeExecutor CreateExecutor(Mock<IExchangeClient> client)
    {
        var data = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        data.Setup(d => d.LoadRiskConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RiskConfig { MaxSlippagePercent = 0 });
        data.Setup(d => d.GetOpenPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Position { Symbol = Symbol, Side = PositionSide.Long, Quantity = 1m }]);
        _ledger = new OrderLedgerFixture(data);

        var risk = new Mock<RiskManager>(null!, null!, null!, null!, null!, NullLogger<RiskManager>.Instance, null!, null!);
        risk.Setup(r => r.ValidateOrderAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<OrderType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RiskCheckResult.Pass());
        return new TradeExecutor(client.Object, risk.Object, data.Object, NullLogger<TradeExecutor>.Instance);
    }

    private static Task<TradeResult> SellHalfAsync(TradeExecutor executor)
        => executor.ExecuteOrderAsync(Symbol, OrderSide.Sell, OrderType.Limit, 0.5m, 100m);

    private static void VerifyPlacedOnce(Mock<IExchangeClient> client, Times times) => client.Verify(c => c.PlaceOrderAsync(
        It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<OrderType>(), It.IsAny<decimal>(),
        It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(),
        It.IsAny<decimal?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), times);

    private static void VerifyConvergenceQueries(Mock<IExchangeClient> client, Times times) => client.Verify(c =>
        c.GetOrderByClientOrderIdAsync(Symbol, It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ExplicitReject_ShouldMarkRecordRejected_AndNeverQueryByClientOrderId()
    {
        var client = CreateClient(new FriendlyException("账户余额不足"));
        using var executor = CreateExecutor(client);

        var result = await SellHalfAsync(executor);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Other, result.FailureCategory);
        Assert.AreEqual("账户余额不足", result.ErrorMessage);
        var persisted = (await _ledger!.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.Failed, persisted.Status);
        Assert.IsNotNull(persisted.CompletedAt);
        Assert.AreEqual(0, (await _ledger.Records.GetUnsettledTradeRecordsAsync()).Count,
            "被拒记录必须终结，否则同一标的的后续订单会被“待核对”冻结");
        VerifyPlacedOnce(client, Times.Once());
        VerifyConvergenceQueries(client, Times.Never());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task WrappedTransportFailure_ShouldConvergeByClientOrderId_NotBeTreatedAsReject()
    {
        // 交易所客户端习惯把 HttpRequestException 包进 FriendlyException：带内层异常 = 结果不确定
        var client = CreateClient(new FriendlyException("交易所请求失败", new HttpRequestException("timeout")));
        client.Setup(c => c.GetOrderByClientOrderIdAsync(Symbol, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeOrderResult
            {
                OrderId = "900",
                Status = "FILLED",
                RequestedQty = 0.5m,
                ExecutedQty = 0.5m,
                AveragePrice = 100m
            });
        using var executor = CreateExecutor(client);
        await _ledger!.Positions.OpenPositionAsync(new Position { Side = PositionSide.Long, Symbol = Symbol, Quantity = 0.5m, EntryPrice = 90m });

        var result = await SellHalfAsync(executor);

        Assert.IsTrue(result.Success, result.ErrorMessage);
        var persisted = (await _ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.Filled, persisted.Status, "回查命中后必须按真实状态落库，而不是记成被拒");
        Assert.AreEqual(900L, persisted.ExchangeOrderId);
        VerifyPlacedOnce(client, Times.Once());
        VerifyConvergenceQueries(client, Times.Once());
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("http")]
    [DataRow("timeout")]
    [DataRow("canceled")]
    [DataRow("unexpected")]
    public async Task AnyOtherFailure_ShouldAlsoConvergeInsteadOfResubmitting(string failureKind)
    {
        Exception failure = failureKind switch
        {
            "http" => new HttpRequestException("connection reset"),
            "timeout" => new TimeoutException("request timed out"),
            "canceled" => new TaskCanceledException("HttpClient.Timeout elapsed"),
            _ => new InvalidOperationException("unexpected response shape")
        };
        var client = CreateClient(failure);
        client.Setup(c => c.GetOrderByClientOrderIdAsync(Symbol, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeOrderResult { OrderId = "901", Status = "NEW", RequestedQty = 0.5m });
        using var executor = CreateExecutor(client);

        await SellHalfAsync(executor);

        VerifyPlacedOnce(client, Times.Once());
        VerifyConvergenceQueries(client, Times.Once());
        var persisted = (await _ledger!.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(901L, persisted.ExchangeOrderId, "回查到的订单号必须回填，之后由状态同步接管");
        Assert.AreNotEqual(TradeRecordStatus.Failed, persisted.Status);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task UnknownOrderState_ShouldFreezeFurtherOrdersOnTheSameSymbol()
    {
        var client = CreateClient(new HttpRequestException("network down"));
        client.Setup(c => c.GetOrderByClientOrderIdAsync(Symbol, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("订单不存在"));
        using var executor = CreateExecutor(client);

        var first = await SellHalfAsync(executor);
        var second = await SellHalfAsync(executor);

        Assert.AreEqual(TradeFailureCategory.OrderStateUnknown, first.FailureCategory);
        Assert.AreEqual(TradeFailureCategory.OrderStateUnknown, second.FailureCategory);
        StringAssert.Contains(second.ErrorMessage ?? string.Empty, "有待核对的下单请求");
        VerifyPlacedOnce(client, Times.Once());
        var unsettled = await _ledger!.Records.GetUnsettledTradeRecordsAsync(Symbol);
        Assert.AreEqual(1, unsettled.Count);
        Assert.AreEqual(0L, unsettled[0].ExchangeOrderId, "查不到订单只能证明状态未知，不能当作未下成");
    }
}
