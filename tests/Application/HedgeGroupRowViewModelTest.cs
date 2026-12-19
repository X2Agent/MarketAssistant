using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels.Trading;

namespace TestMarketAssistant.Application;

/// <summary>
/// 对冲组页的一行：状态与操作入口随组的状态变化，监控读数原地更新，复盘把雷达预期与本组实际并排，
/// 平仓确认框正文必须列出将被平掉的每条腿与方向——用户批准的是这些腿，不是一个笼统的「平仓」。
/// </summary>
[TestClass]
public sealed class HedgeGroupRowViewModelTest
{
    private static readonly TradingEnvironment OkxFutures = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.LiveFutures);
    private static readonly TradingEnvironment BinanceSpot = new(TradingVenue.Binance, TradingMode.LiveSpot);

    private static HedgeLeg Leg(
        int index, TradingEnvironment environment, OrderSide side, HedgeLegStatus status, decimal price = 50_000m, decimal funding = 0m)
    {
        var filled = status is HedgeLegStatus.Open or HedgeLegStatus.Closed;
        return new HedgeLeg
        {
            GroupId = "g",
            Index = index,
            Environment = environment,
            Symbol = "BTCUSDT",
            OpenSide = side,
            TargetQuantity = 0.04m,
            FilledQuantity = filled ? 0.04m : 0m,
            AveragePrice = filled ? price : 0m,
            ClosePrice = status == HedgeLegStatus.Closed ? price : null,
            Fee = filled ? 0.5m : 0m,
            FundingCollectedUsd = funding,
            Status = status
        };
    }

    /// <summary>第 0 腿是 OKX 空头、第 1 腿是币安多头（合约对合约）。</summary>
    private static HedgeGroup Group(
        HedgeState state, HedgeLegStatus okxLeg, HedgeLegStatus binanceLeg,
        decimal? radarNetAnnualizedPercent = null, DateTimeOffset? openedAt = null) => new()
        {
            Id = "g",
            Kind = HedgeKind.FundingSpread,
            BaseAsset = "BTC",
            NotionalUsd = 2_000m,
            State = state,
            RadarNetAnnualizedPercent = radarNetAnnualizedPercent,
            OpenedAt = openedAt ?? DateTimeOffset.UtcNow.AddHours(-30),
            Legs =
        [
            Leg(0, OkxFutures, OrderSide.Sell, okxLeg, 50_100m),
            Leg(1, BinanceFutures, OrderSide.Buy, binanceLeg)
        ]
        };

    private static HedgeGroupRowViewModel Row(HedgeGroup group, HedgeGroupSnapshot? snapshot = null) =>
        new(group, snapshot, new RelayCommand<HedgeGroupRowViewModel>(_ => { }), new RelayCommand<HedgeGroupRowViewModel>(_ => { }));

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, true, DisplayName = "持有中：可以平仓")]
    [DataRow(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Failed, true, DisplayName = "孤腿：剩下的那条腿可以平掉")]
    [DataRow(HedgeState.Orphaned, HedgeLegStatus.Failed, HedgeLegStatus.Pending, false, DisplayName = "孤腿但没有一条确认持仓的腿：没有可平的，只能人工核对后标记已处理")]
    [DataRow(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, false, DisplayName = "已平仓：没有操作")]
    [DataRow(HedgeState.OpeningSecondLeg, HedgeLegStatus.Open, HedgeLegStatus.Pending, false, DisplayName = "开仓进行中：不能平仓，等它收敛")]
    public void CanClose_ShouldOnlyBeOfferedWhenSomethingConfirmedIsHeld(
        HedgeState state, HedgeLegStatus okxLeg, HedgeLegStatus binanceLeg, bool expected)
    {
        var row = Row(Group(state, okxLeg, binanceLeg));

        Assert.AreEqual(expected, row.CanClose);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void StateFlags_ShouldSeparateOpenInProgressOrphanedAndClosedStyles()
    {
        var open = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));
        var opening = Row(Group(HedgeState.OpeningSecondLeg, HedgeLegStatus.Open, HedgeLegStatus.Pending));
        var orphaned = Row(Group(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Failed));
        var closed = Row(Group(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed));
        var failed = Row(Group(HedgeState.Failed, HedgeLegStatus.Failed, HedgeLegStatus.Failed));

        Assert.IsTrue(open.IsOpen);
        Assert.IsTrue(opening.IsInProgress, "开仓进行中用警告色");
        Assert.IsTrue(orphaned.NeedsAttention && orphaned.IsOrphaned, "孤腿用危险色并带处理入口");
        Assert.IsTrue(closed.IsClosed);
        Assert.IsTrue(failed.NeedsAttention, "开仓失败的组状态用危险色");
        Assert.IsFalse(failed.IsClosed, "开仓失败没有结算，不显示净盈亏复盘");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CloseButtonText_ForAnOrphan_ShouldSayItClosesTheRemainingLeg()
    {
        Assert.AreEqual("平仓", Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open)).CloseButtonText);
        Assert.AreEqual("平掉剩余腿", Row(Group(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Failed)).CloseButtonText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CloseConfirmationText_ShouldListEveryHeldLegWithItsClosingDirection()
    {
        var row = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));

        var text = row.CloseConfirmationText;

        StringAssert.Contains(text, "2 条腿");
        StringAssert.Contains(text, $"{TradingEnvironmentService.GetDisplayName(OkxFutures)}：买入平空 0.04 BTCUSDT", "空头腿平仓是买入");
        StringAssert.Contains(text, $"{TradingEnvironmentService.GetDisplayName(BinanceFutures)}：卖出平多 0.04 BTCUSDT", "多头腿平仓是卖出");
        StringAssert.Contains(text, "市价");
        StringAssert.Contains(text, "不可撤销");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CloseConfirmationText_ForASpotLeg_ShouldSayItSellsTheSpot()
    {
        var group = Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open);
        group.Legs[1] = Leg(1, BinanceSpot, OrderSide.Buy, HedgeLegStatus.Open);

        StringAssert.Contains(Row(group).CloseConfirmationText, $"{TradingEnvironmentService.GetDisplayName(BinanceSpot)}：卖出现货 0.04 BTCUSDT");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CloseConfirmationText_ForAnOrphan_ShouldNameOnlyTheLegStillHeldAndWarnAboutTheExposure()
    {
        var row = Row(Group(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Failed));

        var text = row.CloseConfirmationText;

        StringAssert.Contains(text, "1 条腿");
        StringAssert.Contains(text, "买入平空", "只剩 OKX 的空头腿");
        Assert.IsFalse(text.Contains("卖出平多", StringComparison.Ordinal), "币安那条腿没有成交，不在平仓范围里");
        StringAssert.Contains(text, "没有对冲的单边价格风险");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CloseConfirmationText_WithAReading_ShouldIncludeTheUnrealizedPnl()
    {
        var snapshot = new HedgeGroupSnapshot(4m, 0m, 10m, 12.5m);

        StringAssert.Contains(Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open), snapshot).CloseConfirmationText, "+4.00 USDT");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ApplySnapshot_ShouldFillTheLiveReadings()
    {
        var row = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));
        Assert.IsFalse(row.HasSnapshot, "监控还没读到：整排读数不显示");
        Assert.AreEqual("—", row.UnrealizedPnlText);

        row.ApplySnapshot(new HedgeGroupSnapshot(4m, 0m, 10m, 12.5m));

        Assert.IsTrue(row.HasSnapshot);
        Assert.AreEqual("+4.00 USDT", row.UnrealizedPnlText);
        Assert.AreEqual(4m, row.UnrealizedPnlUsd);
        Assert.AreEqual("0.00 USDT", row.NetExposureText);
        Assert.AreEqual("10.0%", row.LiquidationDistanceText);
        Assert.AreEqual("+12.5%", row.CarryText);
        Assert.AreEqual(12.5m, row.CarryAnnualizedPercent);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ApplySnapshot_WithUnknownLiquidationAndCarry_ShouldShowUnknownNotZero()
    {
        var row = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open),
            new HedgeGroupSnapshot(-3m, 2_020m, null, null));

        Assert.AreEqual("-3.00 USDT", row.UnrealizedPnlText);
        Assert.AreEqual("2020.00 USDT", row.NetExposureText);
        Assert.AreEqual("—", row.LiquidationDistanceText, "取不到强平价是「不知道」，不能显示成 0%");
        Assert.AreEqual("—", row.CarryText);
        Assert.IsNull(row.CarryAnnualizedPercent);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ApplySnapshot_ShouldUpdateTheSameRowInPlaceAndNotifyTheBindings()
    {
        var row = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));
        var changed = new List<string?>();
        row.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        row.ApplySnapshot(new HedgeGroupSnapshot(4m, 0m, 10m, 12.5m));

        CollectionAssert.Contains(changed, nameof(HedgeGroupRowViewModel.HasSnapshot), "视图靠它显示整排读数");
        CollectionAssert.Contains(changed, nameof(HedgeGroupRowViewModel.UnrealizedPnlText));
        CollectionAssert.Contains(changed, nameof(HedgeGroupRowViewModel.PeriodText), "持有时长随每轮读数一起走");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarVersusActualText_ShouldPutTheRadarExpectationBesideTheRealizedNetAnnualized()
    {
        var group = Group(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, radarNetAnnualizedPercent: 38.5m);
        group.NetAnnualizedPercent = 41.2m;

        Assert.AreEqual("雷达预期 +38.5% · 本组实际 +41.2%", Row(group).RadarVersusActualText);

        group.NetAnnualizedPercent = -5.4m;
        Assert.AreEqual("雷达预期 +38.5% · 本组实际 -5.4%", Row(group).RadarVersusActualText, "实际为负：预期与现实的差距就是复盘要看的");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarVersusActualText_WhenHeldUnderAnHourOrWithoutARadarNumber_ShouldSayWhyItIsBlank()
    {
        var heldBriefly = Group(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, radarNetAnnualizedPercent: 38.5m);
        heldBriefly.NetAnnualizedPercent = null;

        StringAssert.Contains(Row(heldBriefly).RadarVersusActualText, "本组实际 —（持有不足 1 小时）");

        var withoutRadar = Group(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed);
        withoutRadar.NetAnnualizedPercent = 10m;
        Assert.AreEqual("没有雷达预期 · 本组实际 +10.0%", Row(withoutRadar).RadarVersusActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ClosedGroup_ShouldShowNetPnlWithSignAndTotalFees()
    {
        var group = Group(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed);
        group.NetPnlUsd = 12.34m;

        var row = Row(group);

        Assert.AreEqual("+12.34 USDT", row.NetPnlText);
        Assert.AreEqual(12.34m, row.NetPnlUsd);
        Assert.AreEqual("手续费合计 1.00 USDT", row.FeesText, "两条腿各 0.5");
        Assert.AreEqual("—", Row(Group(HedgeState.Failed, HedgeLegStatus.Failed, HedgeLegStatus.Failed)).NetPnlText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void FundingText_ShouldSumTheLegsAndNameTheLastSettlement()
    {
        var group = Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open);
        Assert.AreEqual("0.00 USDT（暂无结算）", Row(group).FundingText);

        group.Legs[0].FundingCollectedUsd = 1.5m;
        group.Legs[1].FundingCollectedUsd = -0.7m;
        group.Legs[0].FundingSettledThrough = DateTimeOffset.UtcNow.AddHours(-3);

        var row = Row(group);

        Assert.AreEqual(0.8m, row.FundingCollectedUsd);
        StringAssert.StartsWith(row.FundingText, "+0.80 USDT（最近结算 ");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PeriodText_ShouldShowHoldingTimeForLiveGroupsAndTheWholeSpanForClosedOnes()
    {
        var live = Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));
        StringAssert.StartsWith(live.PeriodText, "开仓于 ");
        StringAssert.Contains(live.PeriodText, "持有 1.3 天", "开仓 30 小时前：超过 1 天按天显示");

        var closedGroup = Group(
            HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, openedAt: DateTimeOffset.UtcNow.AddHours(-5));
        closedGroup.ClosedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var closed = Row(closedGroup);
        StringAssert.Contains(closed.PeriodText, " → ");
        StringAssert.Contains(closed.PeriodText, "持有 3.0 小时", "不足 1 天按小时显示，且以平仓时间而不是现在计算");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Legs_ShouldDescribeDirectionStatusFillsFeesAndFunding()
    {
        var group = Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open);
        group.Legs[0].FundingCollectedUsd = 1.2m;

        var rows = Row(group).Legs;

        Assert.HasCount(2, rows);
        Assert.AreEqual(TradingEnvironmentService.GetDisplayName(OkxFutures), rows[0].EnvironmentText);
        Assert.IsTrue(rows[0].IsShort);
        Assert.IsFalse(rows[1].IsShort);
        Assert.IsTrue(rows[0].IsHeld);
        Assert.AreEqual("持有中", rows[0].StatusText);
        StringAssert.Contains(rows[0].DetailText, "数量 0.04");
        StringAssert.Contains(rows[0].DetailText, $"开仓 {PriceFormatter.Format(50_100m, MarketType.Crypto, "BTCUSDT")}");
        StringAssert.Contains(rows[0].DetailText, "手续费 0.50");
        StringAssert.Contains(rows[0].DetailText, "资金费 +1.20", "合约腿显示累计资金费");
        Assert.IsFalse(rows[1].DetailText.Contains("资金费", StringComparison.Ordinal), "没有资金费流水的腿不显示这一项");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Legs_WhenALegNeverFilled_ShouldShowTheTargetQuantityAndNeedAttention()
    {
        var rows = Row(Group(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Pending)).Legs;

        StringAssert.Contains(rows[1].DetailText, "目标数量 0.04");
        Assert.IsFalse(rows[1].DetailText.Contains("开仓", StringComparison.Ordinal), "没有成交就没有开仓价");
        Assert.IsTrue(rows[1].NeedsAttention, "状态未知的腿要用警告色提醒用户核对");
        Assert.IsFalse(rows[1].IsHeld);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Title_ShouldNameTheAssetAndTheKind()
    {
        Assert.AreEqual("BTC · 跨所资金费差", Row(Group(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open)).Title);
    }
}
