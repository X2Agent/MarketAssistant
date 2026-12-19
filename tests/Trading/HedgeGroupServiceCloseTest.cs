using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲平仓与结算：两条腿并发 reduceOnly 平仓、净盈亏 = 已实现盈亏 − 手续费 + 资金费，
/// 一条平不掉转孤腿且另一条照常平掉，已被强平的腿按参考价估算而不是卡死整组。
/// </summary>
[TestClass]
public sealed class HedgeGroupServiceCloseTest
{
    private HedgeRig? _rig;

    [TestCleanup]
    public void Cleanup() => _rig?.Dispose();

    /// <summary>开好一个持有中的跨所对冲组：OKX 空 0.04 @ 50100、币安多 0.04 @ 50000，每笔手续费 0.5。</summary>
    private async Task<(HedgeRig Rig, HedgeGroup Group)> OpenGroupAsync()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.FillPrice = 50_100m;
        var opened = await rig.Service.OpenAsync(rig.FundingSpreadPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        return (rig, opened.Group!);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ShouldCloseBothLegsAndSettleTheNetPnlIncludingFunding()
    {
        var (rig, group) = await OpenGroupAsync();
        await rig.Service.Repository.AddFundingAsync(group.Id, 0, 1.0m, DateTimeOffset.UtcNow);
        rig.Okx.FillPrice = 50_060m;
        rig.Binance.FillPrice = 50_030m;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        var closed = result.Group;
        Assert.AreEqual(HedgeState.Closed, closed.State);
        Assert.AreEqual("用户平仓", closed.ExitReason);
        Assert.IsNotNull(closed.ClosedAt);
        // OKX 空头：(50100 − 50060) × 0.04 = +1.6；币安多头：(50030 − 50000) × 0.04 = +1.2
        Assert.AreEqual(1.6m, closed.Legs[0].RealizedPnl);
        Assert.AreEqual(1.2m, closed.Legs[1].RealizedPnl);
        Assert.AreEqual(50_060m, closed.Legs[0].ClosePrice);
        Assert.IsTrue(closed.Legs.All(leg => leg.Status == HedgeLegStatus.Closed));
        // 净盈亏 = 2.8 − 手续费 4 × 0.5 + 资金费 1.0
        Assert.AreEqual(1.8m, closed.NetPnlUsd);
        Assert.IsNull(closed.NetAnnualizedPercent, "持有不足 1 小时，年化没有意义");

        var okxClose = rig.Okx.Closes.Single();
        Assert.AreEqual(OrderSide.Buy, okxClose.Side);
        Assert.AreEqual(0.04m, okxClose.Quantity);
        var binanceClose = rig.Binance.Closes.Single();
        Assert.AreEqual(OrderSide.Sell, binanceClose.Side);
        Assert.AreEqual(0.04m, binanceClose.Quantity);

        var persisted = (await rig.Service.GetGroupsAsync()).Single();
        Assert.AreEqual(HedgeState.Closed, persisted.State);
        Assert.AreEqual(1.8m, persisted.NetPnlUsd);
        StringAssert.Contains(rig.HedgeAlerts.Last().Content, "+1.80");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_AfterTenDays_ShouldAnnualizeTheNetPnlOnTheLargerLegNotional()
    {
        var (rig, group) = await OpenGroupAsync();
        await rig.Service.Repository.AddFundingAsync(group.Id, 0, 1.0m, DateTimeOffset.UtcNow);
        await rig.BackdateGroupAsync(group.Id, TimeSpan.FromDays(10));
        rig.Okx.FillPrice = 50_060m;
        rig.Binance.FillPrice = 50_030m;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        // 净 1.8 USDT ÷ 较大一条腿名义 2004（0.04 × 50100）= 0.0898%，按 10 天年化 ≈ 3.278%
        Assert.AreEqual(3.278m, result.Group.NetAnnualizedPercent!.Value, 0.01m);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenOneLegCannotBeClosed_ShouldOrphanTheGroupAndStillCloseTheOtherLeg()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Binance.OnPlace = order => order.ReduceOnly ? throw new FriendlyException("平仓被拒") : null;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(HedgeState.Orphaned, result.Group.State);
        Assert.AreEqual(HedgeLegStatus.Closed, result.Group.Legs[0].Status, "一条平不掉不能拖累另一条也不平");
        Assert.AreEqual(HedgeLegStatus.Open, result.Group.Legs[1].Status);
        Assert.AreEqual(3, rig.Binance.Closes.Count(), "平不掉的腿最多重试 3 次");
        Assert.IsEmpty(rig.Okx.Positions.Where(pair => pair.Value != 0));
        var alert = rig.HedgeAlerts.Last();
        Assert.AreEqual(AlertLevel.Critical, alert.Level);
        Assert.AreEqual(TradingEnvironmentKeys.From(HedgeRig.BinanceFuturesEnvironment), alert.Scope);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_OnAnOrphanedGroup_ShouldCloseOnlyTheRemainingLegAndSettleBothLegs()
    {
        var (rig, group) = await OpenGroupAsync();
        var failBinanceClose = true;
        rig.Binance.OnPlace = order => order.ReduceOnly && failBinanceClose ? throw new FriendlyException("平仓被拒") : null;
        rig.Okx.FillPrice = 50_060m;
        await rig.Service.CloseAsync(group.Id, "用户平仓");
        var okxClosesAfterFirstAttempt = rig.Okx.Closes.Count();

        // 人工处理后（例如补足保证金）再次平仓：只会处理仍持有的那条腿
        failBinanceClose = false;
        rig.Binance.FillPrice = 50_030m;
        var retry = await rig.Service.CloseAsync(group.Id, "人工处理孤腿");

        Assert.IsTrue(retry.Success, retry.Message);
        Assert.AreEqual(HedgeState.Closed, retry.Group.State);
        Assert.AreEqual(okxClosesAfterFirstAttempt, rig.Okx.Closes.Count(), "已平掉的腿不能再下平仓单");
        // 已实现盈亏 1.6 + 1.2，手续费 4 × 0.5
        Assert.AreEqual(0.8m, retry.Group.NetPnlUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenALegWasAlreadyLiquidated_ShouldTreatItAsClosedAtTheReferencePrice()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Binance.Positions.Clear(); // 币安腿在交易所已被强平，持仓不存在

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        var liquidated = result.Group.Legs[1];
        Assert.AreEqual(HedgeLegStatus.Closed, liquidated.Status);
        Assert.AreEqual(rig.SpotPrice, liquidated.ClosePrice, "已不在交易所的腿按参考价估算平仓价");
        Assert.AreEqual(0.5m, liquidated.Fee, "估算平仓不产生新的手续费，只剩开仓那笔");
        StringAssert.Contains(result.Group.StateNote ?? string.Empty, "不在交易所");
        Assert.IsEmpty(rig.Binance.Closes, "没有持仓就不能发 reduceOnly 平仓单");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ForAGroupThatIsNotOpen_ShouldThrow()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.OnPlace = _ => throw new FriendlyException("交易所拒绝");
        var failed = (await rig.Service.OpenAsync(rig.FundingSpreadPlan())).Group!;
        Assert.AreEqual(HedgeState.Failed, failed.State);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.CloseAsync(failed.Id, "用户平仓"));
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.CloseAsync("missing", "用户平仓"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ForAnOrphanWithoutAnyConfirmedLeg_ShouldThrowAndKeepTheState()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.OnPlace = _ => throw new HttpRequestException("timeout"); // 第一腿状态未知：两条腿都没有确认持仓
        var orphan = (await rig.Service.OpenAsync(rig.FundingSpreadPlan())).Group!;
        Assert.AreEqual(HedgeState.Orphaned, orphan.State);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.CloseAsync(orphan.Id, "用户平仓"));

        Assert.AreEqual(HedgeState.Orphaned, (await rig.Service.GetGroupsAsync()).Single().State);
    }

    // ---------- 腿是否还在交易所 ----------

    private static HedgeLeg Leg(TradingEnvironment environment, OrderSide side, decimal filled) => new()
    {
        GroupId = "g",
        Index = 0,
        Environment = environment,
        Symbol = "BTCUSDT",
        OpenSide = side,
        FilledQuantity = filled
    };

    [TestMethod]
    [TestCategory("Unit")]
    public async Task LegExists_ForFuturesLegs_ShouldMatchThePositionDirection()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.Positions["BTCUSDT"] = -0.04m;

        Assert.IsTrue(await rig.Service.LegExistsAsync(Leg(HedgeRig.OkxFuturesEnvironment, OrderSide.Sell, 0.04m), default));
        Assert.IsFalse(
            await rig.Service.LegExistsAsync(Leg(HedgeRig.OkxFuturesEnvironment, OrderSide.Buy, 0.04m), default),
            "方向相反的持仓不是这条腿");
        Assert.IsFalse(
            await rig.Service.LegExistsAsync(Leg(HedgeRig.BinanceFuturesEnvironment, OrderSide.Sell, 0.04m), default),
            "别的环境的持仓不能算在这条腿头上");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task LegExists_ForSpotLegs_ShouldCompareTheBaseAssetBalanceWithTheLegQuantity()
    {
        var rig = _rig = new HedgeRig();
        rig.Spot.Client.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [new ExchangeBalance { Asset = "BTC", Free = 0.03m, Locked = 0.01m }]
            });

        Assert.IsTrue(await rig.Service.LegExistsAsync(Leg(HedgeRig.BinanceSpotEnvironment, OrderSide.Buy, 0.04m), default));
        Assert.IsFalse(
            await rig.Service.LegExistsAsync(Leg(HedgeRig.BinanceSpotEnvironment, OrderSide.Buy, 0.05m), default),
            "余额（含冻结）不足腿的数量：币已经被卖掉了一部分");
    }

    // ---------- 逐单确认不挡平仓 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WithPerOrderConfirmationEnabled_ShouldNotBeBlockedByIt()
    {
        var (rig, group) = await OpenGroupAsync();
        // 逐单确认已打开且没有人响应确认框：平仓单若被要求确认就会被拒，一条腿平掉、另一条留下敞口
        await rig.RequirePerOrderConfirmationAsync();

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(HedgeState.Closed, result.Group.State);
        Assert.AreEqual(1, rig.Okx.Closes.Count());
        Assert.AreEqual(1, rig.Binance.Closes.Count());
    }

    // ---------- 部分平仓 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenALegIsOnlyPartiallyClosed_ShouldKeepTheRemainderOpenAndAccumulateTheRealizedPnl()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.FillPrice = 50_060m;
        rig.Binance.FillPrice = 50_030m;
        var binancePartial = true;
        rig.Binance.OnPlace = order =>
            order.ReduceOnly && binancePartial ? rig.Binance.Filled(order, 0.01m, "PARTIALLY_FILLED") : null;

        var first = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsFalse(first.Success);
        Assert.AreEqual(HedgeState.Orphaned, first.Group.State, "币安腿只平掉一部分：OKX 腿已平，剩下单边敞口，不能记成已平仓");
        Assert.AreEqual(HedgeLegStatus.Closed, first.Group.Legs[0].Status);
        var remaining = first.Group.Legs[1];
        Assert.AreEqual(HedgeLegStatus.Open, remaining.Status);
        Assert.AreEqual(0.03m, remaining.FilledQuantity, "持仓量要扣掉已平的部分，下次才不会多平");
        Assert.AreEqual(0.3m, remaining.RealizedPnl, "已平的 0.01：(50030 − 50000) × 0.01");

        binancePartial = false;
        var second = await rig.Service.CloseAsync(group.Id, "人工处理孤腿");

        Assert.IsTrue(second.Success, second.Message);
        Assert.AreEqual(0.03m, rig.Binance.Closes.Last().Quantity, "第二次只平剩下的 0.03");
        Assert.AreEqual(0.03m * 30m + 0.3m, second.Group.Legs[1].RealizedPnl, "两次平仓的盈亏累加，后一笔不能覆盖前一笔");
        // 已实现：OKX (50100 − 50060) × 0.04 = 1.6，币安 0.3 + 0.9 = 1.2；手续费：OKX 0.5 × 2，币安 0.5 × 3
        Assert.AreEqual(2.8m - 2.5m, second.Group.NetPnlUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenBothLegsAreOnlyPartiallyClosed_ShouldReturnToOpenWithTheRemainders()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.OnPlace = order => order.ReduceOnly ? rig.Okx.Filled(order, 0.01m, "PARTIALLY_FILLED") : null;
        rig.Binance.OnPlace = order => order.ReduceOnly ? rig.Binance.Filled(order, 0.01m, "PARTIALLY_FILLED") : null;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(HedgeState.Open, result.Group.State, "两条腿都还留着：仍是对冲，回到持有中，可以再点一次平仓");
        CollectionAssert.AreEqual(new[] { 0.03m, 0.03m }, result.Group.Legs.Select(leg => leg.FilledQuantity).ToArray());
        Assert.IsTrue(result.Group.Legs.All(leg => leg.Status == HedgeLegStatus.Open));
    }

    // ---------- 现货手续费以基础币扣除留下的零头 ----------

    private static ExchangeOrderResult BoughtWithBaseAssetFee(FakeVenue spot, PlacedOrder order)
    {
        var result = spot.Filled(order, order.Quantity);
        result.FillCommission = order.Quantity * 0.001m; // 0.04 × 0.1% = 0.00004 BTC，扣的是币
        result.CommissionAsset = "BTC";
        return result;
    }

    /// <summary>让币安现货账户真的持有这些 BTC：现货卖出的风控会按交易所的基础币余额校验。</summary>
    private static void HoldSpotCoins(HedgeRig rig, decimal btc) =>
        rig.Spot.Client.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances =
                [
                    new ExchangeBalance { Asset = "USDT", Free = 10_000m },
                    new ExchangeBalance { Asset = "BTC", Free = btc }
                ]
            });

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ForACarryGroupWhoseSpotFeeWasTakenInCoins_ShouldTreatTheSubStepRemainderAsClosed()
    {
        var rig = _rig = new HedgeRig();
        rig.Spot.OnPlace = order => order.Side == OrderSide.Buy ? BoughtWithBaseAssetFee(rig.Spot, order) : null;
        var opened = await rig.Service.OpenAsync(rig.SpotPerpPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        var spotLeg = opened.Group!.Legs.Single(leg => !leg.Environment.IsFutures);
        Assert.AreEqual(0.03996m, spotLeg.FilledQuantity, "手续费 0.00004 BTC 以币扣除：到手 0.04 − 0.00004");
        Assert.IsEmpty(rig.Okx.Closes, "差额 0.00004 小于 OKX 最小下单量 0.01，削减单只会被交易所拒绝，不发");
        Assert.IsNull(opened.Group.StateNote);

        // 交易所只能按步长 0.001 卖出：0.03996 卖得出去的是 0.039，余下 0.00096 是零头
        HoldSpotCoins(rig, 0.03996m);
        rig.Spot.OnPlace = order => order.Side == OrderSide.Sell ? rig.Spot.Filled(order, 0.039m) : null;
        rig.Spot.FillPrice = 50_100m;
        var result = await rig.Service.CloseAsync(opened.Group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(HedgeState.Closed, result.Group.State);
        var closedSpot = result.Group.Legs.Single(leg => !leg.Environment.IsFutures);
        Assert.AreEqual(HedgeLegStatus.Closed, closedSpot.Status);
        Assert.AreEqual(0.039m * 100m, closedSpot.RealizedPnl);
        StringAssert.Contains(result.Group.StateNote ?? string.Empty, "留下 0.00096 BTC");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenTheSpotLegSellsOnlyPartOfItsHolding_ShouldKeepTheRemainderOpen()
    {
        var rig = _rig = new HedgeRig();
        var opened = await rig.Service.OpenAsync(rig.SpotPerpPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        HoldSpotCoins(rig, 0.04m);
        rig.Spot.OnPlace = order => order.Side == OrderSide.Sell ? rig.Spot.Filled(order, 0.01m, "PARTIALLY_FILLED") : null;

        var result = await rig.Service.CloseAsync(opened.Group!.Id, "用户平仓");

        Assert.IsFalse(result.Success);
        Assert.AreEqual(HedgeState.Orphaned, result.Group.State, "永续腿已平、现货只卖掉一部分：剩下的现货是单边敞口");
        var spot = result.Group.Legs.Single(leg => !leg.Environment.IsFutures);
        Assert.AreEqual(HedgeLegStatus.Open, spot.Status);
        Assert.AreEqual(0.03m, spot.FilledQuantity, "0.04 − 已卖出的 0.01，远大于一个步长，不是零头");
    }

    // ---------- 币安现货没有上市的币 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ForACoinBinanceSpotDoesNotList_ShouldStillCloseBothLegs()
    {
        var rig = _rig = new HedgeRig();
        rig.UnlistedOnBinanceSpot.Add("XYZUSDT");
        var group = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "XYZ");
        rig.Okx.Positions["XYZUSDT"] = -0.04m;
        rig.Binance.Positions["XYZUSDT"] = 0.04m;

        // 参考价只用来做风控估值：币安现货查不到这个币不是故障，取两腿开仓均价；不能让平仓在拿参考价这一步崩掉
        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(HedgeState.Closed, result.Group.State);
        Assert.AreEqual(1, rig.Okx.Closes.Count());
        Assert.AreEqual(1, rig.Binance.Closes.Count());
    }
}
