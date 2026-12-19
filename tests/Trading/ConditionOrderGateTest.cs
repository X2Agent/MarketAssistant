using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 条件单（止损 / 止盈 / OCO）不经 <c>ValidateOrderAsync</c>，但停机与对冲腿独占这两道硬闸门不能被它绕过：
/// 否则紧急停止之后策略仍能挂出新单，对冲腿所在的交易对上也会冒出不受对冲服务管理的 reduceOnly 单。
/// 用真实的执行器与风控、假交易所验证。
/// </summary>
[TestClass]
public sealed class ConditionOrderGateTest
{
    private HedgeRig? _rig;

    [TestCleanup]
    public void Cleanup() => _rig?.Dispose();

    private static TradingStrategy CreateStrategy() => new()
    {
        Id = "ai-strategy-1",
        Symbol = "BTCUSDT",
        Type = StrategyType.AISignal,
        Status = StrategyStatus.Active,
        Side = OrderSide.Buy,
        Quantity = 0.04m,
        ExecutionCount = 1,
        StopLossPrice = 45_000m,
        TakeProfitPrice = 60_000m,
        CustomParams = """{"shadowMode":false}"""
    };

    private static TradeExecutor ExecutorOf(HedgeRig rig, TradingEnvironment environment) =>
        rig.Runtimes.GetRuntime(environment).Executor;

    private static TradingHaltState HaltedState() => TradingRuntimeTestKit.CreateHaltState(halted: true, reason: "极端行情");

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PlaceConditionOrder_WithoutHaltOrHedgeLeg_ShouldReachTheExchangeAsAReduceOnlyOrder()
    {
        var rig = _rig = new HedgeRig();

        var result = await ExecutorOf(rig, HedgeRig.BinanceFuturesEnvironment)
            .PlaceConditionOrderAsync(CreateStrategy(), ConditionOrderLeg.Stop);

        Assert.IsTrue(result.Success, result.ErrorMessage);
        Assert.IsTrue(rig.Binance.Placed.Single().ReduceOnly);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PlaceConditionOrder_WhenTradingIsHalted_ShouldRejectWithoutTouchingTheExchange()
    {
        var rig = _rig = new HedgeRig(HaltedState());

        var result = await ExecutorOf(rig, HedgeRig.BinanceFuturesEnvironment)
            .PlaceConditionOrderAsync(CreateStrategy(), ConditionOrderLeg.Stop);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Rejected, result.FailureCategory);
        StringAssert.Contains(result.ErrorMessage ?? string.Empty, "紧急停止");
        Assert.IsEmpty(rig.Binance.Placed);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PlaceConditionOrder_OnASymbolOccupiedByALiveHedgeLeg_ShouldReject()
    {
        var rig = _rig = new HedgeRig();
        await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open);

        var result = await ExecutorOf(rig, HedgeRig.BinanceFuturesEnvironment)
            .PlaceConditionOrderAsync(CreateStrategy(), ConditionOrderLeg.Stop);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Rejected, result.FailureCategory);
        StringAssert.Contains(result.ErrorMessage ?? string.Empty, "对冲腿");
        Assert.IsEmpty(rig.Binance.Placed);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PlaceSpotProtectiveOco_WhenTradingIsHalted_ShouldRejectWithoutTouchingTheExchange()
    {
        var rig = _rig = new HedgeRig(HaltedState());

        var result = await ExecutorOf(rig, HedgeRig.BinanceSpotEnvironment)
            .PlaceSpotProtectiveOcoAsync(CreateStrategy(), 0.04m);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Rejected, result.FailureCategory);
        StringAssert.Contains(result.Error ?? string.Empty, "紧急停止");
        Assert.IsEmpty(rig.Spot.Client.Invocations.Where(call => call.Method.Name == nameof(IExchangeClient.PlaceSpotOcoAsync)));
    }
}
