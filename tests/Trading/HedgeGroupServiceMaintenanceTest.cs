using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲组持有期间的维护：资金费按腿累加（水位保证不漏不重）、与交易所对账（腿消失 → 孤腿或结算）、
/// 进程中断后的收敛、孤腿的人工收尾。核心约束：读取失败绝不当作「腿已不在」，维护与用户的平仓互不抢跑。
/// </summary>
[TestClass]
public sealed class HedgeGroupServiceMaintenanceTest
{
    private HedgeRig? _rig;

    [TestCleanup]
    public void Cleanup() => _rig?.Dispose();

    /// <summary>开好一个持有中的跨所对冲组并把开仓时间改到一天前：OKX 空 0.04 @ 50100（第 0 条腿）、币安多 0.04 @ 50000，每笔手续费 0.5。</summary>
    private async Task<(HedgeRig Rig, HedgeGroup Group)> OpenGroupAsync()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.FillPrice = 50_100m;
        var opened = await rig.Service.OpenAsync(rig.FundingSpreadPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        await rig.BackdateGroupAsync(opened.Group!.Id, TimeSpan.FromDays(1));
        return (rig, opened.Group!);
    }

    private static async Task<HedgeGroup> ReloadAsync(HedgeRig rig, string groupId) =>
        (await rig.Service.GetGroupsAsync()).Single(group => group.Id == groupId);

    // ---------- 资金费记账 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_ShouldAccrueFundingFromBothLegsAndAdvanceEachWatermark()
    {
        var (rig, group) = await OpenGroupAsync();
        var first = DateTimeOffset.UtcNow.AddHours(-16);
        var second = DateTimeOffset.UtcNow.AddHours(-8);
        rig.Okx.FundingLedger.AddRange([new FundingPayment(first, 0.30m), new FundingPayment(second, 0.28m)]);
        rig.Binance.FundingLedger.Add(new FundingPayment(first, -0.05m));

        var maintenance = await rig.Service.MaintainAsync(group.Id, default);

        Assert.IsNotNull(maintenance);
        var legs = maintenance.Group.Legs;
        Assert.AreEqual(0.58m, legs[0].FundingCollectedUsd, "OKX 空头两次收取");
        Assert.AreEqual<DateTimeOffset?>(second, legs[0].FundingSettledThrough);
        Assert.AreEqual(-0.05m, legs[1].FundingCollectedUsd, "币安多头支付");
        Assert.AreEqual<DateTimeOffset?>(first, legs[1].FundingSettledThrough);
        var persisted = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(0.58m, persisted.Legs[0].FundingCollectedUsd);
        Assert.AreEqual(-0.05m, persisted.Legs[1].FundingCollectedUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_ShouldNotCountThePaymentAtTheWatermarkAgainAndShouldPickUpNewOnes()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.FundingLedger.Add(new FundingPayment(DateTimeOffset.UtcNow.AddHours(-16), 0.30m));

        await rig.Service.MaintainAsync(group.Id, default);
        await rig.Service.MaintainAsync(group.Id, default); // 查询含水位本身，那一笔已经计过，不能再计一次
        Assert.AreEqual(0.30m, (await ReloadAsync(rig, group.Id)).Legs[0].FundingCollectedUsd);

        rig.Okx.FundingLedger.Add(new FundingPayment(DateTimeOffset.UtcNow.AddHours(-8), 0.27m));
        await rig.Service.MaintainAsync(group.Id, default);
        Assert.AreEqual(0.57m, (await ReloadAsync(rig, group.Id)).Legs[0].FundingCollectedUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhenOneVenuesFundingQueryFails_ShouldKeepItsWatermarkAndStillAccrueTheOtherVenue()
    {
        var (rig, group) = await OpenGroupAsync();
        var settledAt = DateTimeOffset.UtcNow.AddHours(-8);
        rig.Okx.FundingFailure = new HttpRequestException("OKX 账单接口超时");
        rig.Okx.FundingLedger.Add(new FundingPayment(settledAt, 0.30m));
        rig.Binance.FundingLedger.Add(new FundingPayment(settledAt, -0.05m));

        var maintenance = await rig.Service.MaintainAsync(group.Id, default);

        Assert.IsNotNull(maintenance, "一个场所查不到流水不能让整轮维护失败");
        Assert.AreEqual(0m, maintenance.Group.Legs[0].FundingCollectedUsd);
        Assert.IsNull(maintenance.Group.Legs[0].FundingSettledThrough, "失败时水位不动，下一轮从同一位置重试");
        Assert.AreEqual(-0.05m, maintenance.Group.Legs[1].FundingCollectedUsd, "另一个场所照常记账");

        rig.Okx.FundingFailure = null;
        await rig.Service.MaintainAsync(group.Id, default);
        Assert.AreEqual(0.30m, (await ReloadAsync(rig, group.Id)).Legs[0].FundingCollectedUsd, "恢复后补记，不漏");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_ForACarryGroup_ShouldAccrueOnlyThePerpLeg()
    {
        var rig = _rig = new HedgeRig();
        var opened = await rig.Service.OpenAsync(rig.SpotPerpPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        await rig.BackdateGroupAsync(opened.Group!.Id, TimeSpan.FromDays(1));
        rig.Spot.Client.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [new ExchangeBalance { Asset = "BTC", Free = opened.Group.Legs.Single(leg => !leg.Environment.IsFutures).FilledQuantity }]
            });
        rig.Okx.FundingLedger.Add(new FundingPayment(DateTimeOffset.UtcNow.AddHours(-8), 0.30m));

        var maintenance = await rig.Service.MaintainAsync(opened.Group.Id, default);

        Assert.IsNotNull(maintenance);
        Assert.AreEqual(HedgeState.Open, maintenance.Group.State);
        var perp = maintenance.Group.Legs.Single(leg => leg.Environment.IsFutures);
        var spot = maintenance.Group.Legs.Single(leg => !leg.Environment.IsFutures);
        Assert.AreEqual(0.30m, perp.FundingCollectedUsd);
        Assert.AreEqual(0m, spot.FundingCollectedUsd, "现货腿没有资金费");
        Assert.IsNull(spot.FundingSettledThrough);
        Assert.IsTrue(maintenance.Readings[spot.Index].Exists, "现货腿按余额判断仍持有");
    }

    // ---------- 对账 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhenThePositionQueryFails_ShouldThrowAndLeaveTheGroupOpen()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.Client.Setup(client => client.GetPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("OKX 持仓接口超时"));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => rig.Service.MaintainAsync(group.Id, default));

        var persisted = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(HedgeState.Open, persisted.State, "读取失败不等于腿消失，不能据此改状态");
        Assert.IsTrue(persisted.Legs.All(leg => leg.Status == HedgeLegStatus.Open));
        Assert.IsEmpty(rig.HedgeAlerts.Where(alert => alert.Title.StartsWith("对冲孤腿", StringComparison.Ordinal)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhenALegVanishedAndTheOtherRemains_ShouldMarkTheGroupOrphanedAndAlertOnlyOnce()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Binance.Positions.Clear(); // 币安多头腿在交易所被强平

        var maintenance = await rig.Service.MaintainAsync(group.Id, default);

        var orphaned = maintenance!.Group;
        Assert.AreEqual(HedgeState.Orphaned, orphaned.State);
        Assert.AreEqual(HedgeLegStatus.Open, orphaned.Legs[0].Status);
        Assert.AreEqual(HedgeLegStatus.Closed, orphaned.Legs[1].Status);
        Assert.AreEqual(rig.SpotPrice, orphaned.Legs[1].ClosePrice, "已不在交易所的腿按行情价估算平仓价");
        var alert = rig.HedgeAlerts.Single(item => item.Title.StartsWith("对冲孤腿", StringComparison.Ordinal));
        Assert.AreEqual(AlertLevel.Critical, alert.Level);
        Assert.AreEqual(AlertTradingImpact.RequireConfirmation, alert.TradingImpact);
        Assert.AreEqual(TradingEnvironmentKeys.From(HedgeRig.OkxFuturesEnvironment), alert.Scope, "敞口在 OKX 腿，联动门作用域取 OKX 环境");

        await rig.Service.MaintainAsync(group.Id, default);

        Assert.AreEqual(
            1, rig.HedgeAlerts.Count(item => item.Title.StartsWith("对冲孤腿", StringComparison.Ordinal)), "状态没有变化，不能每分钟重复告警");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhenALegVanishedOnACoinBinanceSpotDoesNotList_ShouldEstimateItAtTheLegAverages()
    {
        var rig = _rig = new HedgeRig();
        rig.UnlistedOnBinanceSpot.Add("XYZUSDT");
        var group = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "XYZ");
        rig.Okx.Positions["XYZUSDT"] = -0.04m; // 币安多头腿在交易所被强平

        var maintenance = await rig.Service.MaintainAsync(group.Id, default);

        // 只在 OKX 等场所上市的币，币安现货查不到行情不是故障：对账不能因为拿不到参考价而崩掉
        var orphaned = maintenance!.Group;
        Assert.AreEqual(HedgeState.Orphaned, orphaned.State);
        Assert.AreEqual(HedgeLegStatus.Closed, orphaned.Legs[1].Status);
        Assert.AreEqual(50_000m, orphaned.Legs[1].ClosePrice, "没有现货行情，估算平仓价取这条腿自己的开仓均价");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhenBothLegsVanished_ShouldSettleTheGroupAsClosedOnTheExchange()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Binance.Positions.Clear();
        rig.Okx.Positions.Clear();

        var maintenance = await rig.Service.MaintainAsync(group.Id, default);

        var settled = maintenance!.Group;
        Assert.AreEqual(HedgeState.Closed, settled.State);
        StringAssert.Contains(settled.ExitReason ?? string.Empty, "交易所侧已平仓");
        StringAssert.Contains(settled.StateNote ?? string.Empty, "仅供参考");
        // OKX 空头按行情价 50000 估算：(50100 − 50000) × 0.04 = +4.0；币安多头 0；手续费只有两笔开仓的 2 × 0.5
        Assert.AreEqual(3.0m, settled.NetPnlUsd);
        Assert.IsEmpty(rig.Okx.Closes);
        Assert.IsEmpty(rig.Binance.Closes, "腿已经不在交易所，不能再发平仓单");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_ForAGroupThatIsNotLive_ShouldDoNothing()
    {
        var (rig, group) = await OpenGroupAsync();
        await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsNull(await rig.Service.MaintainAsync(group.Id, default));
        Assert.IsNull(await rig.Service.MaintainAsync("missing", default));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MaintainAsync_WhileACloseIsRunning_ShouldSkipInsteadOfMisreadingTheLegsAsGone()
    {
        var (rig, group) = await OpenGroupAsync();
        var closing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Okx.OnPlace = order =>
        {
            if (order.ReduceOnly)
            {
                closing.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }

            return null;
        };
        var closeTask = Task.Run(() => rig.Service.CloseAsync(group.Id, "用户平仓"));
        await closing.Task;

        var skipped = await rig.Service.MaintainAsync(group.Id, default);

        Assert.IsNull(skipped, "平仓途中腿会逐条消失，此时对账会把它误判成被外部平掉");
        release.SetResult();
        var result = await closeTask;
        Assert.IsTrue(result.Success, result.Message);
    }

    // ---------- 平仓时的资金费与未知腿 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ShouldSweepTheLastFundingBeforeSettling()
    {
        var (rig, group) = await OpenGroupAsync();
        var settledAt = DateTimeOffset.UtcNow.AddHours(-1);
        rig.Okx.FundingLedger.Add(new FundingPayment(settledAt, 0.40m));
        rig.Binance.FundingLedger.Add(new FundingPayment(settledAt, -0.10m));

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, result.Message);
        // 平仓价与开仓价相同，已实现盈亏为 0；净盈亏 = 4 笔手续费 −2.0 + 资金费 (0.40 − 0.10)
        Assert.AreEqual(-1.7m, result.Group.NetPnlUsd, "监控还没来得及记的资金费要在结算前补记");
        Assert.AreEqual(0.40m, result.Group.Legs[0].FundingCollectedUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenTheFinalFundingSweepFails_ShouldStillSettleAndSayTheFundingMayBeIncomplete()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.FundingFailure = new HttpRequestException("OKX 账单接口超时");

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsTrue(result.Success, "平仓已经成功，资金费核对失败不能让它回滚或卡住结算");
        Assert.AreEqual(HedgeState.Closed, result.Group.State);
        StringAssert.Contains(result.Group.StateNote ?? string.Empty, "资金费最后一次核对失败");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_WhenNeitherLegCanBeClosed_ShouldLeaveTheHedgeOpenAndReportTheFailure()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.OnPlace = order => order.ReduceOnly ? throw new FriendlyException("平仓被拒") : null;
        rig.Binance.OnPlace = order => order.ReduceOnly ? throw new FriendlyException("平仓被拒") : null;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Message, "平仓未完成");
        Assert.AreEqual(HedgeState.Open, result.Group.State, "两条腿都还在，对冲仍然完好，用户可以重试");
        Assert.IsNull(result.Group.ExitReason);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ForAnOrphanThatAlsoHasAnUnknownLeg_ShouldCloseTheKnownLegAndStayOrphaned()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Pending);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;

        var result = await rig.Service.CloseAsync(group.Id, "用户平仓");

        Assert.IsFalse(result.Success, "还有订单状态未知的腿，不能当作已经平完");
        Assert.AreEqual(HedgeState.Orphaned, result.Group.State);
        Assert.AreEqual(HedgeLegStatus.Closed, result.Group.Legs[0].Status);
        Assert.AreEqual(HedgeLegStatus.Pending, result.Group.Legs[1].Status);
        StringAssert.Contains(result.Message, "状态未知");
    }

    // ---------- 进程中断后的收敛 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenOpeningWasInterruptedBeforeAnyFill_ShouldOrphanBecauseTheOrderMayHaveLanded()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.OpeningFirstLeg, HedgeLegStatus.Pending, HedgeLegStatus.Pending);

        await rig.Service.RecoverInterruptedAsync(default);

        var recovered = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(HedgeState.Orphaned, recovered.State);
        StringAssert.Contains(recovered.StateNote ?? string.Empty, "中断");
        Assert.AreEqual(AlertLevel.Critical, rig.HedgeAlerts.Single(alert => alert.Title.StartsWith("对冲孤腿", StringComparison.Ordinal)).Level);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenTheSecondLegWasPendingAndTheFirstIsHeld_ShouldOrphanWithTheFirstLegExposed()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.OpeningSecondLeg, HedgeLegStatus.Open, HedgeLegStatus.Pending);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;

        await rig.Service.RecoverInterruptedAsync(default);

        Assert.AreEqual(HedgeState.Orphaned, (await ReloadAsync(rig, group.Id)).State);
        var alert = rig.HedgeAlerts.Single(item => item.Title.StartsWith("对冲孤腿", StringComparison.Ordinal));
        Assert.AreEqual(TradingEnvironmentKeys.From(HedgeRig.OkxFuturesEnvironment), alert.Scope, "已确认持仓的 OKX 腿是敞口所在");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenBothLegsFilledButTheStateLagged_ShouldMoveTheGroupToOpen()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.OpeningSecondLeg, HedgeLegStatus.Open, HedgeLegStatus.Open);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        rig.Binance.Positions["BTCUSDT"] = 0.04m;

        await rig.Service.RecoverInterruptedAsync(default);

        Assert.AreEqual(HedgeState.Open, (await ReloadAsync(rig, group.Id)).State, "腿先于状态落库：腿都成交了，只是状态还没推进");
        Assert.IsEmpty(rig.HedgeAlerts);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenAnInterruptedCloseNeverHappened_ShouldReturnTheGroupToOpen()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Closing, HedgeLegStatus.Open, HedgeLegStatus.Open, exitReason: "用户平仓");
        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        rig.Binance.Positions["BTCUSDT"] = 0.04m;

        await rig.Service.RecoverInterruptedAsync(default);

        var recovered = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(HedgeState.Open, recovered.State);
        Assert.IsNull(recovered.ExitReason, "平仓没有发生，上次的平仓原因不再成立");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenAnInterruptedCloseLeftOneLegHeld_ShouldOrphan()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Closing, HedgeLegStatus.Closed, HedgeLegStatus.Open, exitReason: "用户平仓");
        rig.Binance.Positions["BTCUSDT"] = 0.04m;

        await rig.Service.RecoverInterruptedAsync(default);

        Assert.AreEqual(HedgeState.Orphaned, (await ReloadAsync(rig, group.Id)).State, "一条平掉、一条还在：单边敞口");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenAnInterruptedCloseHadClosedBothLegs_ShouldSettle()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Closing, HedgeLegStatus.Closed, HedgeLegStatus.Closed, exitReason: "用户平仓");

        await rig.Service.RecoverInterruptedAsync(default);

        var settled = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(HedgeState.Closed, settled.State);
        Assert.IsNotNull(settled.NetPnlUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhenARollbackHadAlreadyFlattenedTheFirstLeg_ShouldEndAsFailedNotClosed()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.RollingBack, HedgeLegStatus.Closed, HedgeLegStatus.Failed);

        await rig.Service.RecoverInterruptedAsync(default);

        var recovered = await ReloadAsync(rig, group.Id);
        Assert.AreEqual(HedgeState.Failed, recovered.State, "第二腿从没成交：这是一次失败的开仓，不是一次完成的对冲");
        StringAssert.Contains(recovered.StateNote ?? string.Empty, "已无敞口");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RecoverInterruptedAsync_WhileACloseIsRunning_ShouldLeaveItAlone()
    {
        var (rig, group) = await OpenGroupAsync();
        var closing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Okx.OnPlace = order =>
        {
            if (order.ReduceOnly)
            {
                closing.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }

            return null;
        };
        var closeTask = Task.Run(() => rig.Service.CloseAsync(group.Id, "用户平仓"));
        await closing.Task;

        await rig.Service.RecoverInterruptedAsync(default);

        Assert.AreEqual(HedgeState.Closing, (await ReloadAsync(rig, group.Id)).State, "正在进行的平仓不是「被中断」，不能被恢复流程接管");
        release.SetResult();
        Assert.IsTrue((await closeTask).Success);
    }

    // ---------- 孤腿的人工收尾 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphanAsync_WhileALegIsStillHeldOnTheExchange_ShouldRefuse()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Pending);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.ResolveOrphanAsync(group.Id));

        StringAssert.Contains(exception.Message, "仍有持仓");
        Assert.AreEqual(HedgeState.Orphaned, (await ReloadAsync(rig, group.Id)).State);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphanAsync_WhenNothingWasEverFilled_ShouldEndAsFailedAndReleaseTheOrphanGate()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Pending, HedgeLegStatus.Pending);

        var result = await rig.Service.ResolveOrphanAsync(group.Id);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(HedgeState.Failed, result.Group.State);
        Assert.IsTrue(result.Group.Legs.All(leg => leg.Status == HedgeLegStatus.Failed), "订单状态未知的腿经人工核对后按没有成交记");
        var expectedTitle = $"对冲孤腿（{group.Id[..8]}）";
        CollectionAssert.Contains(
            rig.Cleared.Select(item => item.Title).ToList(), expectedTitle, "组结束后要释放孤腿告警登记的联动门");
        CollectionAssert.Contains(
            rig.Cleared.Where(item => item.Title == expectedTitle).Select(item => item.Scope).ToList(),
            TradingEnvironmentKeys.From(HedgeRig.OkxFuturesEnvironment));
        CollectionAssert.Contains(
            rig.Cleared.Where(item => item.Title == expectedTitle).Select(item => item.Scope).ToList(),
            TradingEnvironmentKeys.From(HedgeRig.BinanceFuturesEnvironment), "两条腿的环境都要清：不知道告警当时挂在哪个环境");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphanAsync_WhenTheRemainingLegIsAlreadyGoneFromTheExchange_ShouldSettleBothLegs()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Closed, HedgeLegStatus.Open);
        // 币安多头腿已被用户在交易所手动平掉：持仓不存在

        var result = await rig.Service.ResolveOrphanAsync(group.Id);

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(HedgeState.Closed, result.Group.State);
        Assert.AreEqual("人工处理孤腿", result.Group.ExitReason);
        Assert.IsNotNull(result.Group.NetPnlUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphanAsync_ForAGroupThatIsNotOrphaned_ShouldThrow()
    {
        var (rig, group) = await OpenGroupAsync();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.ResolveOrphanAsync(group.Id));
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Service.ResolveOrphanAsync("missing"));
    }

    // ---------- 结算后释放告警 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseAsync_ShouldReleaseTheOrphanAndExitAdviceAlertsOfTheSettledGroup()
    {
        var (rig, group) = await OpenGroupAsync();

        await rig.Service.CloseAsync(group.Id, "用户平仓");

        var titles = rig.Cleared.Select(item => item.Title).ToList();
        CollectionAssert.Contains(titles, $"对冲孤腿（{group.Id[..8]}）");
        CollectionAssert.Contains(titles, $"对冲建议退出（{group.Id[..8]}）");
    }
}
