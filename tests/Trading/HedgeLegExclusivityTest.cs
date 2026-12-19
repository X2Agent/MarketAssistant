using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲腿独占（端到端：真实风控、执行器与 SQLite，只有交易所是假的）：
/// 对冲组存续期间，同一环境同一合约上的非对冲订单一律在风控处被拒，不会走到交易所；
/// 其它合约、其它环境不受影响；组平掉后合约立即放开；「全部平仓」走专用通道，不受这道闸门影响。
/// </summary>
[TestClass]
public sealed class HedgeLegExclusivityTest
{
    private HedgeRig? _rig;

    [TestCleanup]
    public void Cleanup() => _rig?.Dispose();

    private async Task<(HedgeRig Rig, HedgeGroup Group)> OpenGroupAsync()
    {
        var rig = _rig = new HedgeRig();
        var opened = await rig.Service.OpenAsync(rig.FundingSpreadPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        return (rig, opened.Group!);
    }

    private static Task<TradeResult> BuyAsync(
        HedgeRig rig, TradingEnvironment environment, string symbol, decimal quantity = 0.01m, decimal price = 50_000m) =>
        rig.Runtimes.GetRuntime(environment).Executor.ExecuteOrderAsync(
            symbol, OrderSide.Buy, OrderType.Market, quantity, price, strategyId: "strategy-1");

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ANonHedgeOrderOnAHedgedSymbol_ShouldBeRejectedBeforeReachingTheExchange()
    {
        var (rig, _) = await OpenGroupAsync();
        var placedBefore = rig.Binance.Placed.Count;

        var result = await BuyAsync(rig, HedgeRig.BinanceFuturesEnvironment, "BTCUSDT");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Rejected, result.FailureCategory);
        StringAssert.Contains(result.ErrorMessage ?? string.Empty, "对冲腿");
        Assert.HasCount(placedBefore, rig.Binance.Placed, "风控拒单：订单不会发到交易所");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task OtherSymbolsAndOtherEnvironments_ShouldNotBeAffectedByTheHedgeLegs()
    {
        var (rig, _) = await OpenGroupAsync();

        var otherSymbol = await BuyAsync(rig, HedgeRig.BinanceFuturesEnvironment, "ETHUSDT", quantity: 0.1m, price: 3_000m);
        var otherEnvironment = await BuyAsync(rig, HedgeRig.BinanceSpotEnvironment, "BTCUSDT");

        Assert.IsTrue(otherSymbol.Success, otherSymbol.ErrorMessage);
        Assert.IsTrue(otherEnvironment.Success, otherEnvironment.ErrorMessage);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task OnceTheGroupIsClosed_TheSymbolShouldBeFreeAgain()
    {
        var (rig, group) = await OpenGroupAsync();
        Assert.IsFalse((await BuyAsync(rig, HedgeRig.BinanceFuturesEnvironment, "BTCUSDT")).Success);

        var closed = await rig.Service.CloseAsync(group.Id, "用户平仓");
        var afterClose = await BuyAsync(rig, HedgeRig.BinanceFuturesEnvironment, "BTCUSDT");

        Assert.IsTrue(closed.Success, closed.Message);
        Assert.IsTrue(afterClose.Success, afterClose.ErrorMessage);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TheEmergencyClose_ShouldStillCloseTheHedgeLegThroughItsDedicatedChannel()
    {
        var (rig, _) = await OpenGroupAsync();
        var executor = rig.Runtimes.GetRuntime(HedgeRig.BinanceFuturesEnvironment).Executor;

        // 币安腿是多头：「全部平仓」卖出同样数量
        var result = await executor.ExecuteEmergencyCloseAsync("BTCUSDT", OrderSide.Sell, rig.Binance.Positions["BTCUSDT"], 50_000m);

        Assert.IsTrue(result.Success, result.ErrorMessage);
        Assert.AreEqual(0m, rig.Binance.Positions["BTCUSDT"]);
    }
}
