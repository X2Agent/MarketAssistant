using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲持有监控：每轮收敛中断的中间态、对账、记账，把实时读数（浮盈亏、净敞口、最近强平距离、当前资金费年化）发布成快照；
/// 资金费方向反转时提示建议退出（只提示、只提示一次、恢复后解除），并替没有环境监控器驱动的环境评估强平距离。
/// </summary>
[TestClass]
public sealed class HedgeMonitorTest
{
    private HedgeRig? _rig;
    private HedgeMonitor? _monitor;

    [TestCleanup]
    public void Cleanup()
    {
        _monitor?.Dispose();
        _rig?.Dispose();
    }

    private HedgeMonitor CreateMonitor(HedgeRig rig) =>
        _monitor = new HedgeMonitor(rig.Service, rig.Runtimes, rig.Derivatives, NullLogger<HedgeMonitor>.Instance, adviceInterval: TimeSpan.Zero);

    private async Task<(HedgeRig Rig, HedgeGroup Group)> OpenGroupAsync()
    {
        var rig = _rig = new HedgeRig();
        rig.Okx.FillPrice = 50_100m;
        var opened = await rig.Service.OpenAsync(rig.FundingSpreadPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        return (rig, opened.Group!);
    }

    private static IReadOnlyList<AlertEvent> Advice(HedgeRig rig) =>
        [.. rig.HedgeAlerts.Where(alert => alert.Title.StartsWith("对冲建议退出", StringComparison.Ordinal))];

    private static IReadOnlyList<AlertEvent> Imbalance(HedgeRig rig) =>
        [.. rig.HedgeAlerts.Where(alert => alert.Title.StartsWith("对冲净敞口失衡", StringComparison.Ordinal))];

    private static bool ImbalanceCleared(HedgeRig rig) =>
        rig.Cleared.Any(item => item.Title.StartsWith("对冲净敞口失衡", StringComparison.Ordinal));

    // ---------- 纯计算 ----------

    private static HedgeGroup GroupOf(TradingEnvironment shortEnvironment, TradingEnvironment longEnvironment) => new()
    {
        Id = "g",
        Kind = HedgeKind.FundingSpread,
        BaseAsset = "BTC",
        NotionalUsd = 2_000m,
        OpenedAt = DateTimeOffset.UtcNow,
        Legs =
        [
            new HedgeLeg
            {
                GroupId = "g", Index = 0, Environment = shortEnvironment, Symbol = "BTCUSDT", OpenSide = OrderSide.Sell,
                FilledQuantity = 0.04m, AveragePrice = 50_100m, Status = HedgeLegStatus.Open
            },
            new HedgeLeg
            {
                GroupId = "g", Index = 1, Environment = longEnvironment, Symbol = "BTCUSDT", OpenSide = OrderSide.Buy,
                FilledQuantity = 0.04m, AveragePrice = 50_000m, Status = HedgeLegStatus.Open
            }
        ]
    };

    private static CrossVenueDerivatives Live(decimal? okx, decimal? binance, VenueDataStatus okxStatus = VenueDataStatus.Available) => new()
    {
        Symbol = "BTC",
        Venues =
        [
            new VenueDerivativesQuote { Venue = "OKX", Status = okxStatus, AnnualizedFundingPercent = okx },
            new VenueDerivativesQuote { Venue = "Binance", Status = VenueDataStatus.Available, AnnualizedFundingPercent = binance }
        ]
    };

    [TestMethod]
    [TestCategory("Unit")]
    public void CarryAnnualizedPercent_ForACrossVenueSpread_ShouldBeTheShortLegRateMinusTheLongLegRate()
    {
        var group = GroupOf(HedgeRig.OkxFuturesEnvironment, HedgeRig.BinanceFuturesEnvironment);

        Assert.AreEqual(43.8m, HedgeMonitor.CarryAnnualizedPercent(group, Live(54.75m, 10.95m)));
        Assert.AreEqual(-6m, HedgeMonitor.CarryAnnualizedPercent(group, Live(5m, 11m)), "空头腿的费率掉到多头腿之下：每期净付出");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CarryAnnualizedPercent_ForACarryGroup_ShouldBeTheShortLegRateOnly()
    {
        var group = GroupOf(HedgeRig.OkxFuturesEnvironment, HedgeRig.BinanceSpotEnvironment);

        Assert.AreEqual(54.75m, HedgeMonitor.CarryAnnualizedPercent(group, Live(54.75m, 10.95m)), "现货腿没有资金费，不能拿币安永续的费率去减");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CarryAnnualizedPercent_WhenAVenueHasNoRate_ShouldBeUnknownNotZero()
    {
        var group = GroupOf(HedgeRig.OkxFuturesEnvironment, HedgeRig.BinanceFuturesEnvironment);

        Assert.IsNull(HedgeMonitor.CarryAnnualizedPercent(group, Live(null, 10.95m, VenueDataStatus.Failed)), "取不到费率是「不知道」，不能当 0");
        Assert.IsNull(HedgeMonitor.CarryAnnualizedPercent(group, Live(54.75m, null)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Snapshot_ShouldComputeUnrealizedPnlNetExposureAndTheNearestLiquidation()
    {
        var group = GroupOf(HedgeRig.OkxFuturesEnvironment, HedgeRig.BinanceFuturesEnvironment);
        var readings = new Dictionary<int, LegReading>
        {
            [0] = new LegReading(true, 0.04m, 50_500m, 55_550m),
            [1] = new LegReading(true, 0.04m, 50_500m, 45_450m)
        };

        var snapshot = HedgeGroupSnapshot.From(group, readings, 12.5m);

        // 空头 (50500 − 50100) × 0.04 × −1 = −16；多头 (50500 − 50000) × 0.04 = +20
        Assert.AreEqual(4m, snapshot.UnrealizedPnlUsd);
        Assert.AreEqual(0m, snapshot.NetExposureUsd, "两条腿数量相等：没有净敞口");
        Assert.AreEqual(10m, snapshot.MinLiquidationDistancePercent!.Value, 0.0001m);
        Assert.AreEqual(12.5m, snapshot.CarryAnnualizedPercent);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Snapshot_WhenALegIsGone_ShouldReportTheRemainingLegAsNetExposure()
    {
        var group = GroupOf(HedgeRig.OkxFuturesEnvironment, HedgeRig.BinanceFuturesEnvironment);
        var readings = new Dictionary<int, LegReading> { [1] = new LegReading(true, 0.04m, 50_500m, 0m) };

        var snapshot = HedgeGroupSnapshot.From(group, readings, null);

        Assert.AreEqual(2_020m, snapshot.NetExposureUsd, "0.04 × 50500：只剩一条腿，整条腿都是没有对冲的敞口");
        Assert.IsNull(snapshot.MinLiquidationDistancePercent, "没有强平价就没有强平距离，不能把 0 当真实强平价");
        Assert.IsNull(snapshot.CarryAnnualizedPercent);
    }

    // ---------- 一轮监控 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_ShouldPublishSnapshotsAndEvaluateLiquidationForEnvironmentsWithoutARunningMonitor()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.MarkPrice = 50_500m;
        rig.Okx.LiquidationPrices["BTCUSDT"] = 55_550m;
        rig.Binance.MarkPrice = 50_500m;
        rig.Binance.LiquidationPrices["BTCUSDT"] = 45_450m;
        var monitor = CreateMonitor(rig);
        var published = 0;
        monitor.SnapshotsChanged += () => published++;

        await monitor.RunOnceAsync(default);

        var snapshot = monitor.Snapshots[group.Id];
        Assert.AreEqual(4m, snapshot.UnrealizedPnlUsd);
        Assert.AreEqual(10m, snapshot.MinLiquidationDistancePercent!.Value, 0.0001m);
        Assert.AreEqual(1, published);
        Assert.HasCount(1, rig.Runtimes.GetRuntime(HedgeRig.OkxFuturesEnvironment).Liquidation.LatestRisks, "OKX 环境没有监控器在跑，由对冲监控代为评估强平距离");
        Assert.HasCount(1, rig.Runtimes.GetRuntime(HedgeRig.BinanceFuturesEnvironment).Liquidation.LatestRisks);

        // 组平掉以后：上一轮评估过的环境再评估一次，评估器见到持仓已平才会解除它登记过的联动门
        await rig.Service.CloseAsync(group.Id, "用户平仓");
        await monitor.RunOnceAsync(default);

        Assert.IsEmpty(monitor.Snapshots);
        Assert.IsEmpty(rig.Runtimes.GetRuntime(HedgeRig.OkxFuturesEnvironment).Liquidation.LatestRisks);
        Assert.IsEmpty(rig.Runtimes.GetRuntime(HedgeRig.BinanceFuturesEnvironment).Liquidation.LatestRisks);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_ShouldRaiseTheExitAdviceOnceWhenTheSpreadTurnsNegativeAndClearItWhenItRecovers()
    {
        var (rig, group) = await OpenGroupAsync();
        var monitor = CreateMonitor(rig);

        await monitor.RunOnceAsync(default);
        Assert.IsEmpty(Advice(rig), "默认是 OKX 年化 54.75%、币安 10.95%：利差为正，不需要退出");
        Assert.AreEqual(43.8m, monitor.Snapshots[group.Id].CarryAnnualizedPercent!.Value, 0.01m);

        rig.OkxSource.FundingRate = 0.00005m; // OKX 年化掉到 5.475%，低于币安的 10.95%
        await monitor.RunOnceAsync(default);
        await monitor.RunOnceAsync(default);

        var advice = Advice(rig);
        Assert.HasCount(1, advice, "条件持续成立期间只提示一次");
        Assert.AreEqual(AlertLevel.Warning, advice[0].Level);
        Assert.AreEqual(AlertTradingImpact.None, advice[0].TradingImpact, "建议退出只是提示，不能锁住联动门");
        StringAssert.Contains(advice[0].Content, "-5.5%");
        Assert.IsLessThan(0m, monitor.Snapshots[group.Id].CarryAnnualizedPercent!.Value);
        Assert.IsEmpty(rig.Cleared.Where(item => item.Title.StartsWith("对冲建议退出", StringComparison.Ordinal)));
        Assert.AreEqual(HedgeState.Open, (await rig.Service.GetGroupsAsync()).Single().State, "只提示，不动仓位");
        Assert.IsEmpty(rig.Okx.Closes);

        rig.OkxSource.FundingRate = 0.0005m;
        await monitor.RunOnceAsync(default);
        Assert.IsTrue(rig.Cleared.Any(item => item.Title.StartsWith("对冲建议退出", StringComparison.Ordinal)), "利差恢复后解除，让下一次反转可以立即再告警");

        rig.OkxSource.FundingRate = 0.00005m;
        await monitor.RunOnceAsync(default);
        Assert.HasCount(2, Advice(rig));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_WhenTheRatesCannotBeRead_ShouldNeitherRaiseNorClearTheAdvice()
    {
        var (rig, group) = await OpenGroupAsync();
        var monitor = CreateMonitor(rig);
        rig.OkxSource.FundingRate = 0.00005m;
        await monitor.RunOnceAsync(default);
        Assert.HasCount(1, Advice(rig));

        // 行情来源整体故障：聚合器把它们标成 Failed，费率是「不知道」，不能当作利差已恢复而解除告警
        rig.OkxSource.Fail = true;
        rig.BinanceSource.Fail = true;
        await monitor.RunOnceAsync(default);

        Assert.IsEmpty(rig.Cleared.Where(item => item.Title.StartsWith("对冲建议退出", StringComparison.Ordinal)));
        Assert.HasCount(1, Advice(rig));
        Assert.IsLessThan(0m, monitor.Snapshots[group.Id].CarryAnnualizedPercent!.Value, "沿用上一次读到的费率");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_ShouldRaiseTheImbalanceAlertOnceWhenALegShrinksAndClearItWhenItRecovers()
    {
        var (rig, group) = await OpenGroupAsync();
        var monitor = CreateMonitor(rig);

        await monitor.RunOnceAsync(default);
        Assert.IsEmpty(Imbalance(rig), "两条腿数量相等：没有净敞口");

        // 少 0.001 BTC 约 50 USDT，占单腿名义本金 2000 的 2.5%：尾数级差异不是失衡
        rig.Okx.Positions["BTCUSDT"] = -0.039m;
        await monitor.RunOnceAsync(default);
        Assert.IsEmpty(Imbalance(rig));

        // OKX 腿只剩一半：净敞口约 1000 USDT，占 50%
        rig.Okx.Positions["BTCUSDT"] = -0.02m;
        await monitor.RunOnceAsync(default);
        await monitor.RunOnceAsync(default);

        var alerts = Imbalance(rig);
        Assert.HasCount(1, alerts, "失衡持续期间只提示一次");
        Assert.AreEqual(AlertLevel.Warning, alerts[0].Level);
        Assert.AreEqual(AlertTradingImpact.None, alerts[0].TradingImpact, "只是提示，不能锁住联动门");
        StringAssert.Contains(alerts[0].Content, "净敞口约 1,001 USDT");
        StringAssert.Contains(alerts[0].Content, "50%");
        Assert.IsGreaterThan(0m, monitor.Snapshots[group.Id].NetExposureUsd);
        Assert.AreEqual(HedgeState.Open, (await rig.Service.GetGroupsAsync()).Single().State, "只提示，不动仓位");
        Assert.IsEmpty(rig.Okx.Closes);
        Assert.IsEmpty(rig.Binance.Closes);
        Assert.IsFalse(ImbalanceCleared(rig));

        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        await monitor.RunOnceAsync(default);
        Assert.IsTrue(ImbalanceCleared(rig), "回到容差内后解除，让下一次失衡可以立即再告警");

        rig.Okx.Positions["BTCUSDT"] = -0.02m;
        await monitor.RunOnceAsync(default);
        Assert.HasCount(2, Imbalance(rig));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_WhenTheShrunkenLegDisappears_ShouldLeaveItToTheOrphanAlertAndClearTheImbalanceAlert()
    {
        var (rig, group) = await OpenGroupAsync();
        var monitor = CreateMonitor(rig);
        rig.Okx.Positions["BTCUSDT"] = -0.02m;
        await monitor.RunOnceAsync(default);
        Assert.HasCount(1, Imbalance(rig));

        // 剩下的一半也被强平：整条腿不在交易所，对冲组转孤腿
        rig.Okx.Positions["BTCUSDT"] = 0m;
        await monitor.RunOnceAsync(default);

        Assert.AreEqual(HedgeState.Orphaned, (await rig.Service.GetGroupsAsync()).Single(item => item.Id == group.Id).State);
        Assert.HasCount(1, Imbalance(rig), "孤腿由孤腿告警负责，不再重复提示净敞口");
        Assert.IsTrue(rig.HedgeAlerts.Any(alert => alert.Level == AlertLevel.Critical), "孤腿的 Critical 告警照常发出");
        Assert.IsTrue(ImbalanceCleared(rig), "不再是持有中的组：失衡告警随之解除，不留着挡在孤腿告警前面");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_ShouldClearTheImbalanceAlertWhenTheGroupIsClosed()
    {
        var (rig, group) = await OpenGroupAsync();
        var monitor = CreateMonitor(rig);
        rig.Okx.Positions["BTCUSDT"] = -0.02m;
        await monitor.RunOnceAsync(default);
        Assert.HasCount(1, Imbalance(rig));

        await rig.Service.CloseAsync(group.Id, "用户平仓");
        await monitor.RunOnceAsync(default);

        Assert.IsTrue(ImbalanceCleared(rig), "组结算后释放它登记过的全部告警");
        Assert.IsEmpty(monitor.Snapshots);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_ShouldConvergeAnInterruptedGroupBeforeMaintainingTheRest()
    {
        var rig = _rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.OpeningSecondLeg, HedgeLegStatus.Open, HedgeLegStatus.Pending);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        var monitor = CreateMonitor(rig);

        await monitor.RunOnceAsync(default);

        Assert.AreEqual(HedgeState.Orphaned, (await rig.Service.GetGroupsAsync()).Single(item => item.Id == group.Id).State);
        Assert.IsTrue(monitor.Snapshots.ContainsKey(group.Id), "孤腿的敞口更需要被监控");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RunOnceAsync_WhenOneGroupCannotBeRead_ShouldStillMaintainTheOthers()
    {
        var rig = _rig = new HedgeRig();
        var unreadable = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "BTC");
        var healthy = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "ETH");
        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        rig.Binance.Positions["BTCUSDT"] = 0.04m;
        rig.Okx.Positions["ETHUSDT"] = -0.04m;
        rig.Binance.Positions["ETHUSDT"] = 0.04m;
        rig.Okx.Client.Setup(client => client.GetPositionsAsync(It.Is<string?>(symbol => symbol == "BTCUSDT"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("OKX 持仓接口超时"));
        var monitor = CreateMonitor(rig);

        await monitor.RunOnceAsync(default);

        Assert.IsFalse(monitor.Snapshots.ContainsKey(unreadable.Id), "读不到交易所的组没有读数，也不能被改状态");
        Assert.IsTrue(monitor.Snapshots.ContainsKey(healthy.Id), "一个组读不到交易所不能挡住其余组的对账");
        Assert.AreEqual(HedgeState.Open, (await rig.Service.GetGroupsAsync()).Single(item => item.Id == unreadable.Id).State);
    }
}
