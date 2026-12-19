using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.TrackRecord;

namespace TestMarketAssistant.Application;

/// <summary>
/// 雷达机会战绩统计口径的单元测试（纯函数）：窗口边界、收取与支付相抵、「没有数据」不等于 0 收益、
/// 毛收益为正与覆盖成本的判定边界、小样本只给计数、兑现率取中位数。口径见 docs/backtest-metrics.md §七。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class RadarRecordStatisticsTest
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private static SettledFunding After(TimeSpan elapsed, decimal rate) => new(CreatedAt + elapsed, rate);

    private static SettledFunding[] EveryEightHours(int count, decimal rate) =>
        [.. Enumerable.Range(1, count).Select(index => After(TimeSpan.FromHours(8 * index), rate))];

    /// <summary>默认成本 30 bps、参考持有期 30 天：7 天已实现毛收益要超过 7 bps 才覆盖成本。</summary>
    private static RadarRecord Record(
        RadarRecordStatus status, decimal? realizedGrossBps = null, decimal expectedGrossBps = 100m, decimal costBps = 30m) =>
        new(
            Id: 1,
            Key: "FundingSpread:BTC:空 Hyperliquid / 多 Binance",
            Kind: ArbitrageKind.FundingSpread,
            Symbol: "BTC",
            Structure: "空 Hyperliquid / 多 Binance",
            IncomeLeg: new OpportunityLeg("Hyperliquid", "BTC"),
            PayLeg: new OpportunityLeg("Binance", "BTCUSDT"),
            ExpectedGrossBps: expectedGrossBps,
            CostBps: costBps,
            CreatedAt: CreatedAt,
            Status: status,
            RealizedGrossBps: realizedGrossBps,
            SettlementCount: status == RadarRecordStatus.Settled ? 21 : null);

    private static List<RadarRecord> Settled(int count, decimal realizedGrossBps) =>
        [.. Enumerable.Range(0, count).Select(_ => Record(RadarRecordStatus.Settled, realizedGrossBps))];

    [TestMethod]
    public void Evaluate_FundingSpread_RealizedIsIncomeMinusPayInBasisPoints()
    {
        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(3, 0.0004m), EveryEightHours(3, 0.0001m));

        Assert.AreEqual(RadarRecordStatus.Settled, evaluation.Status);
        Assert.AreEqual(9m, evaluation.RealizedGrossBps, "(0.0012 − 0.0003) × 10 000");
        Assert.AreEqual(3, evaluation.SettlementCount);
    }

    [TestMethod]
    public void Evaluate_SpotPerp_HasNoPayLeg()
    {
        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(3, 0.0004m), pay: null);

        Assert.AreEqual(RadarRecordStatus.Settled, evaluation.Status);
        Assert.AreEqual(12m, evaluation.RealizedGrossBps);
    }

    [TestMethod]
    public void Evaluate_WindowExcludesTheStartInstantAndIncludesTheEndInstant()
    {
        SettledFunding[] income =
        [
            After(TimeSpan.Zero, 0.0100m),
            After(TimeSpan.FromHours(1), 0.0002m),
            After(Window, 0.0003m),
            After(Window + TimeSpan.FromMilliseconds(1), 0.0100m)
        ];

        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, income, pay: null);

        Assert.AreEqual(5m, evaluation.RealizedGrossBps, "记录时刻已结算的那一次开仓者拿不到，窗口之后的不属于本条记录");
        Assert.AreEqual(2, evaluation.SettlementCount);
    }

    [TestMethod]
    public void Evaluate_PayExceedingIncome_IsSettledWithNegativeRealized()
    {
        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(3, 0.0001m), EveryEightHours(3, 0.0004m));

        Assert.AreEqual(RadarRecordStatus.Settled, evaluation.Status);
        Assert.AreEqual(-9m, evaluation.RealizedGrossBps);
    }

    [TestMethod]
    public void Evaluate_IncomeAndPayCancellingOut_IsSettledAtZeroNotNoData()
    {
        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(3, 0.0002m), EveryEightHours(3, 0.0002m));

        Assert.AreEqual(RadarRecordStatus.Settled, evaluation.Status);
        Assert.AreEqual(0m, evaluation.RealizedGrossBps);
    }

    [TestMethod]
    public void Evaluate_IncomeSideWithoutSettlementsInTheWindow_IsNoDataNotZero()
    {
        SettledFunding[] beforeTheWindow = [After(TimeSpan.FromHours(-8), 0.0004m)];

        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, beforeTheWindow, EveryEightHours(3, 0.0001m));

        Assert.AreEqual(RadarRecordStatus.NoData, evaluation.Status);
        Assert.IsNull(evaluation.RealizedGrossBps, "没有数据不能当成 0 收益");
        Assert.AreEqual(0, evaluation.SettlementCount);
    }

    [TestMethod]
    public void Evaluate_PaySideWithoutSettlementsInTheWindow_IsNoData()
    {
        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(3, 0.0004m), pay: []);

        Assert.AreEqual(RadarRecordStatus.NoData, evaluation.Status);
        Assert.IsNull(evaluation.RealizedGrossBps);
        Assert.AreEqual(3, evaluation.SettlementCount);
    }

    [TestMethod]
    public void Evaluate_WhenTheWindowStartHasNoSettlements_IsNoDataInsteadOfFreezingTruncatedData()
    {
        // 1 小时结算的合约被单页 100 条截断：只剩窗口最后 4 天的结算，开头 3 天缺失。
        // 拿这批残缺数据算出的「已实现」会偏低，且一旦写成 Settled 就再也不会重取
        var truncated = Enumerable.Range(0, 100)
            .Select(index => After(Window - TimeSpan.FromHours(index), 0.0001m))
            .ToArray();

        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, truncated, pay: null);

        Assert.AreEqual(RadarRecordStatus.NoData, evaluation.Status);
        Assert.IsNull(evaluation.RealizedGrossBps);
        Assert.AreEqual(100, evaluation.SettlementCount);
    }

    [TestMethod]
    public void Evaluate_WhenThePaySideIsTruncated_IsNoDataEvenIfTheIncomeSideIsComplete()
    {
        var truncatedPay = Enumerable.Range(0, 40).Select(index => After(Window - TimeSpan.FromHours(index), 0.0001m)).ToArray();

        var evaluation = RadarRecordStatistics.Evaluate(CreatedAt, EveryEightHours(21, 0.0004m), truncatedPay);

        Assert.AreEqual(RadarRecordStatus.NoData, evaluation.Status);
        Assert.IsNull(evaluation.RealizedGrossBps, "一侧残缺就算不出净利差，不能把残缺的一侧当成少付");
    }

    [TestMethod]
    public void Evaluate_FirstSettlementExactlyOneMaxIntervalAfterTheRecord_IsStillComplete()
    {
        // 结算周期最长 8 小时：记录后第一次结算最晚落在 +8 小时，恰好 +8 小时是完整的，多 1 毫秒则说明漏了一次
        var onTheBoundary = RadarRecordStatistics.Evaluate(
            CreatedAt, [After(RadarRecordStatistics.MaxSettlementInterval, 0.0004m)], pay: null);
        var justPast = RadarRecordStatistics.Evaluate(
            CreatedAt, [After(RadarRecordStatistics.MaxSettlementInterval + TimeSpan.FromMilliseconds(1), 0.0004m)], pay: null);

        Assert.AreEqual(RadarRecordStatus.Settled, onTheBoundary.Status);
        Assert.AreEqual(RadarRecordStatus.NoData, justPast.Status);
    }

    [TestMethod]
    public void IsGrossPositive_NeedsASettledRecordWithRealizedAboveZero()
    {
        Assert.IsTrue(Record(RadarRecordStatus.Settled, 0.1m).IsGrossPositive);
        Assert.IsFalse(Record(RadarRecordStatus.Settled, 0m).IsGrossPositive, "收支相抵不是毛收益为正");
        Assert.IsFalse(Record(RadarRecordStatus.Settled, -5m).IsGrossPositive);
        Assert.IsFalse(Record(RadarRecordStatus.Pending).IsGrossPositive);
        Assert.IsFalse(Record(RadarRecordStatus.NoData).IsGrossPositive);
    }

    [TestMethod]
    public void CoversCost_IsDecidedByTheRealizedGrossExtrapolatedToTheReferenceHoldingPeriod()
    {
        var atBreakEven = Record(RadarRecordStatus.Settled, 7m);
        var justAbove = Record(RadarRecordStatus.Settled, 7.01m);

        Assert.AreEqual(30m, atBreakEven.ExtrapolatedGrossBps, "7 bps × 30 ÷ 7 天 = 30 bps，恰好等于一次性成本");
        Assert.IsFalse(atBreakEven.CoversCost, "必须严格盖过成本，与雷达「净值为正」一致");
        Assert.IsTrue(atBreakEven.IsGrossPositive);
        Assert.IsTrue(justAbove.CoversCost);
        Assert.IsFalse(Record(RadarRecordStatus.Settled, 5m).CoversCost, "毛收益为正但外推后不够付成本");
        Assert.IsFalse(Record(RadarRecordStatus.Settled, -5m).CoversCost);
        Assert.IsFalse(Record(RadarRecordStatus.Settled, 8m, costBps: 38m).CoversCost, "成本更高的结构（期现）门槛也更高：8 bps 外推 34.3 bps，盖不过 38 bps");
        Assert.IsTrue(Record(RadarRecordStatus.Settled, 9m, costBps: 38m).CoversCost, "9 bps 外推 38.6 bps，盖过 38 bps");
    }

    [TestMethod]
    public void CoversCost_ImpliesGrossPositive_AndPendingOrNoDataNeverQualify()
    {
        var records = new[] { -50m, -1m, 0m, 1m, 7m, 8m, 100m }
            .Select(realized => Record(RadarRecordStatus.Settled, realized))
            .ToList();

        Assert.IsTrue(records.All(record => !record.CoversCost || record.IsGrossPositive), "成本恒为正，覆盖成本的一定毛收益为正");
        Assert.IsNull(Record(RadarRecordStatus.Pending).ExtrapolatedGrossBps);
        Assert.IsFalse(Record(RadarRecordStatus.Pending).CoversCost);
        Assert.IsFalse(Record(RadarRecordStatus.NoData).CoversCost);
    }

    [TestMethod]
    public void Summarize_UnderMinimumSamples_ReturnsCountsOnly()
    {
        List<RadarRecord> records =
        [
            .. Settled(29, 50m),
            Record(RadarRecordStatus.Pending),
            Record(RadarRecordStatus.Pending),
            Record(RadarRecordStatus.NoData)
        ];

        var summary = RadarRecordStatistics.Summarize(records);

        Assert.AreEqual(29, summary.Settled);
        Assert.AreEqual(2, summary.Pending);
        Assert.AreEqual(1, summary.NoData);
        Assert.AreEqual(32, summary.Total);
        Assert.AreEqual(29, summary.GrossPositive, "计数照给");
        Assert.AreEqual(29, summary.CostCovered);
        Assert.IsFalse(summary.HasEnoughSamples);
        Assert.IsNull(summary.GrossPositiveRate);
        Assert.IsNull(summary.CostCoverageRate);
        Assert.IsNull(summary.MedianRealization);
        Assert.IsFalse(summary.IsEvidenceWeak);
        Assert.AreEqual("29/30", summary.HeadlineText);
        Assert.AreEqual("已评估 29 · 待评估 2 · 无数据 1", summary.CountsText);
        Assert.AreEqual(string.Empty, summary.CostCoverageText);
        Assert.AreEqual(string.Empty, summary.RealizationText);
        Assert.DoesNotContain("%", summary.HeadlineCaption, "样本不足时任何文案都不含百分比");
    }

    [TestMethod]
    public void Summarize_AtMinimumSamples_ComputesBothRatesWithWilsonIntervalsAndMedianRealization()
    {
        // 预期均为 100 bps、成本 30 bps：
        // 6 条亏 50（兑现率 −0.5）；6 条赚 5（0.05，毛收益为正但外推 21.4 bps 盖不过成本）；9 条赚 40（0.4）；9 条赚 160（1.6）
        List<RadarRecord> records = [.. Settled(6, -50m), .. Settled(6, 5m), .. Settled(9, 40m), .. Settled(9, 160m)];

        var summary = RadarRecordStatistics.Summarize(records);

        var (grossLow, grossHigh) = SignalStatistics.WilsonInterval(24, 30);
        var (coverLow, coverHigh) = SignalStatistics.WilsonInterval(18, 30);
        Assert.AreEqual(24, summary.GrossPositive);
        Assert.AreEqual(18, summary.CostCovered, "毛收益为正的 24 条里，赚 5 的那 6 条盖不过成本");
        Assert.AreEqual(new RateEstimate(0.8, grossLow, grossHigh), summary.GrossPositiveRate);
        Assert.AreEqual(new RateEstimate(0.6, coverLow, coverHigh), summary.CostCoverageRate);
        Assert.IsTrue(summary.HasEnoughSamples);
        Assert.IsTrue(summary.IsEvidenceWeak, "30 条样本的 95% 区间宽于 20 个百分点");
        Assert.AreEqual(0.4m, summary.MedianRealization, "中位数不受个别大幅兑现的拉动；平均数是 0.51");
        Assert.AreEqual("80.0%", summary.HeadlineText);
        Assert.Contains("毛收益为正率", summary.HeadlineCaption);
        Assert.DoesNotContain("命中", summary.HeadlineCaption, "雷达卡不用「命中」一词，避免与信号战绩的净收益口径混读");
        Assert.Contains("覆盖成本率 60.0%", summary.CostCoverageText);
        Assert.AreEqual("兑现率中位数 40.0%（已实现 ÷ 预期）", summary.RealizationText);
    }

    [TestMethod]
    public void Summarize_GrossPositiveWithoutCoveringCost_RaisesOnlyTheGrossPositiveRate()
    {
        List<RadarRecord> records = Settled(30, 5m);

        var summary = RadarRecordStatistics.Summarize(records);

        Assert.AreEqual(30, summary.GrossPositive);
        Assert.AreEqual(0, summary.CostCovered);
        Assert.AreEqual(1.0, summary.GrossPositiveRate!.Rate);
        Assert.AreEqual(0.0, summary.CostCoverageRate!.Rate, "费率方向站住了，但 7 天收益外推后付不起一次性成本");
        Assert.IsFalse(summary.IsEvidenceWeak);
    }

    [TestMethod]
    public void Summarize_EitherIntervalBeingWide_FlagsWeakEvidence()
    {
        // 毛收益为正 30/30（区间窄），覆盖成本 15/30（区间宽）
        List<RadarRecord> records = [.. Settled(15, 5m), .. Settled(15, 40m)];

        var summary = RadarRecordStatistics.Summarize(records);

        Assert.IsFalse(summary.GrossPositiveRate!.IsWeak);
        Assert.IsTrue(summary.CostCoverageRate!.IsWeak);
        Assert.IsTrue(summary.IsEvidenceWeak, "任一比例的区间过宽，都不足以下结论");
    }

    [TestMethod]
    public void Summarize_PendingAndNoDataNeverEnterTheRates()
    {
        List<RadarRecord> records =
        [
            .. Settled(30, 50m),
            .. Enumerable.Repeat(Record(RadarRecordStatus.Pending), 10),
            .. Enumerable.Repeat(Record(RadarRecordStatus.NoData), 5)
        ];

        var summary = RadarRecordStatistics.Summarize(records);

        Assert.AreEqual(30, summary.Settled);
        Assert.AreEqual(1.0, summary.GrossPositiveRate!.Rate);
        Assert.AreEqual(1.0, summary.CostCoverageRate!.Rate);
        Assert.AreEqual(45, summary.Total);
    }

    [TestMethod]
    public void Summarize_LargeSample_IsNotFlaggedAsWeakEvidence()
    {
        List<RadarRecord> records = [.. Settled(80, 50m), .. Settled(20, -50m)];

        var summary = RadarRecordStatistics.Summarize(records);

        Assert.AreEqual(0.8, summary.GrossPositiveRate!.Rate);
        Assert.AreEqual(0.8, summary.CostCoverageRate!.Rate);
        Assert.IsFalse(summary.IsEvidenceWeak, "100 条样本的区间已窄于 20 个百分点");
    }
}
