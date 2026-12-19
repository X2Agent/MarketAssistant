using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利机会的结论档位（值得做 / 可观察 / 不建议）：判定口径与机会行展示属性的映射。
/// 结论是纯计算，这里用固定输入手算断言，不依赖网络。
/// 页面归属：结论直接标在套利雷达的机会行上（原独立的「套利分析」页已并入雷达页）。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class ArbitrageVerdictTest
{
    private static CostAnalysis Analysis(
        decimal grossBps = 155.9m, decimal costBps = 30m, string[]? risks = null, string[]? facts = null) =>
        new(
            NotionalUsd: 10_000m,
            GrossBps: grossBps,
            CostBps: costBps,
            Costs: [new CostLine("吃单手续费", 20m), new CostLine("价差与滑点", 10m)],
            Risks: risks ?? ["两条永续腿都按 2x 杠杆，单边行情约 49.5% 就会强平其中一条（粗估）"],
            Facts: facts ?? ["容量粗估：以较小一侧永续持仓量 $5,000,000 的 1% 计，单笔约 $50,000（粗估，不是订单簿深度）。"],
            NetAnnualizedPercent: 15.3m,
            BreakEvenDays: 5.8m,
            WhyNotDirectly: null,
            CapitalUsd: 10_000m);

    private static ArbitrageOpportunity Opportunity(decimal netBps, CostAnalysis analysis, ArbitrageVerdict? verdict) =>
        new()
        {
            Kind = ArbitrageKind.FundingSpread,
            Symbol = "BTC",
            Structure = "空 Hyperliquid / 多 OKX",
            Summary = "夹具",
            Sources = ["OKX", "Hyperliquid"],
            IncomeLeg = new OpportunityLeg("Hyperliquid", "BTC"),
            PayLeg = new OpportunityLeg("OKX", "BTC-USDT-SWAP"),
            Analysis = analysis with { NetAnnualizedPercent = netBps },
            Verdict = verdict
        };

    [TestMethod]
    public void WorthDoing_WhenNetPositiveHistoryStableAndWithinCapacity()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(ArbitrageKind.SpotPerpCarry, Analysis(), new FundingHistorySummary(0.12m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.WorthDoing, verdict.Level);
        Assert.AreEqual("值得做", verdict.HeadlineText);
        Assert.Contains("近 7 天", verdict.SustainabilityText);
        Assert.Contains("强平", verdict.MainRiskText, "主要风险优先取强平相关的那条");
        Assert.Contains("保本约 5.8 天", verdict.BreakEvenText);
    }

    [TestMethod]
    public void Watchable_WhenHistoryFlipsMoreThanAThird()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(ArbitrageKind.SpotPerpCarry, Analysis(), new FundingHistorySummary(0.05m, 21, 9));

        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level);
        Assert.Contains("9/21", verdict.ReasonText);
    }

    [TestMethod]
    public void Watchable_WhenHistoryIsMissing_NotTreatedAsStable()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(ArbitrageKind.SpotPerpCarry, Analysis(), incomeLegHistory: null);

        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level, "历史取不到时不能判为值得做");
        Assert.Contains("无法确认", verdict.ReasonText);
        Assert.Contains("持续性未知", verdict.SustainabilityText);
    }

    [TestMethod]
    public void Watchable_WhenHistoryCumulativeNotPositive()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(ArbitrageKind.SpotPerpCarry, Analysis(), new FundingHistorySummary(-0.01m, 21, 2));

        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level);
        Assert.Contains("没有持续性", verdict.ReasonText);
    }

    [TestMethod]
    public void NotAdvisable_WhenNetNegative_RegardlessOfHistory()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.SpotPerpCarry, Analysis(grossBps: 10m, costBps: 40m), new FundingHistorySummary(0.12m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.NotAdvisable, verdict.Level);
        Assert.AreEqual("不建议", verdict.HeadlineText);
        Assert.IsTrue(verdict.IsNotAdvisable);
    }

    [TestMethod]
    public void Watchable_WhenNotionalExceedsEstimatedCapacity()
    {
        var analysis = Analysis(risks:
        [
            "两条永续腿都按 2x 杠杆，单边行情约 49.5% 就会强平其中一条（粗估）",
            "名义本金 $10,000 超过粗估容量 $5,000，实际成交冲击会比估算大。"
        ]);

        var verdict = ArbitrageVerdictEvaluator.Evaluate(ArbitrageKind.SpotPerpCarry, analysis, new FundingHistorySummary(0.12m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level);
        Assert.Contains("超过粗估容量", verdict.ReasonText);
    }

    #region 跨所结构：持续性看净利差（收取侧 − 支付侧），不是单看收取侧

    [TestMethod]
    public void Spread_WhenTheNetSpreadIsPositive_IsWorthDoing()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(), new FundingHistorySummary(0.12m, 21, 0), new FundingHistorySummary(0.02m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.WorthDoing, verdict.Level);
        Assert.Contains("+0.100%", verdict.SustainabilityText, "净利差 0.12 − 0.02 = 0.10");
        Assert.Contains("收取侧 +0.120%", verdict.SustainabilityText);
        Assert.Contains("支付侧 +0.020%", verdict.SustainabilityText);
    }

    [TestMethod]
    public void Spread_WhenThePaySideIsMoreExpensiveThanTheIncomeSide_IsNotAFalsePositive()
    {
        // 只看收取侧：累计 +0.05%、从不翻转，会被判成稳定；但支付侧累计 +0.06%，净利差其实是负的
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(), new FundingHistorySummary(0.05m, 21, 0), new FundingHistorySummary(0.06m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level);
        Assert.Contains("净利差", verdict.ReasonText);
        Assert.Contains("没有持续性", verdict.ReasonText);
    }

    [TestMethod]
    public void Spread_WhenBothSidesAreNegativeButTheNetSpreadIsPositive_IsNotAFalseNegative()
    {
        // 只看收取侧：累计 −0.02%、21 次里 21 次为负，会被判成没有持续性；但支付侧更负（−0.10%），做多腿那边净收入，净利差 +0.08%
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(), new FundingHistorySummary(-0.02m, 21, 21), new FundingHistorySummary(-0.10m, 21, 21));

        Assert.AreEqual(ArbitrageVerdictLevel.WorthDoing, verdict.Level, "跨所只判净利差累计方向，不对单侧统计翻转次数");
        Assert.Contains("+0.080%", verdict.SustainabilityText);
    }

    [TestMethod]
    public void Spread_WhenEitherSideHistoryIsMissing_IsNotTreatedAsStable()
    {
        var withoutPay = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(), new FundingHistorySummary(0.12m, 21, 0), payLegHistory: null);
        var withoutIncome = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(), incomeLegHistory: null, new FundingHistorySummary(0.02m, 21, 0));

        foreach (var verdict in new[] { withoutPay, withoutIncome })
        {
            Assert.AreEqual(ArbitrageVerdictLevel.Watchable, verdict.Level, "两侧历史缺一不可，缺一侧就算不出净利差");
            Assert.Contains("无法确认", verdict.ReasonText);
            Assert.Contains("持续性未知", verdict.SustainabilityText);
        }
    }

    [TestMethod]
    public void Spread_WhenNetValueIsNegative_IsStillNotAdvisableRegardlessOfHistory()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.FundingSpread, Analysis(grossBps: 10m, costBps: 40m),
            new FundingHistorySummary(0.12m, 21, 0), new FundingHistorySummary(0.02m, 21, 0));

        Assert.AreEqual(ArbitrageVerdictLevel.NotAdvisable, verdict.Level);
    }

    [TestMethod]
    public void SpotPerp_IgnoresAnyPayLegHistory_BecauseThereIsNoPayLeg()
    {
        var verdict = ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.SpotPerpCarry, Analysis(), new FundingHistorySummary(0.12m, 21, 0), payLegHistory: null);

        Assert.AreEqual(ArbitrageVerdictLevel.WorthDoing, verdict.Level, "期现没有支付侧：只看收取侧，缺支付侧历史不影响结论");
    }

    #endregion

    #region 机会行的结论标签（雷达页直接绑定，不再有独立的结论页）

    [TestMethod]
    public void Opportunity_WithVerdict_ExposesExactlyOneOfTheThreeLevels()
    {
        var worthDoing = Opportunity(15.3m, Analysis(), ArbitrageVerdictEvaluator.Evaluate(
            ArbitrageKind.SpotPerpCarry, Analysis(), new FundingHistorySummary(0.12m, 21, 0)));

        Assert.IsTrue(worthDoing.HasVerdict);
        Assert.IsTrue(worthDoing.IsWorthDoing);
        Assert.IsFalse(worthDoing.IsWatchable);
        Assert.IsFalse(worthDoing.IsNotAdvisable);
    }

    [TestMethod]
    public void Opportunity_WithoutVerdict_ShowsNoLevelTag()
    {
        // CEX-DEX 是单次往返，没有可核对的资金费流水，三档都不该出现
        var cexDex = Opportunity(15.3m, Analysis(), verdict: null);

        Assert.IsFalse(cexDex.HasVerdict);
        Assert.IsFalse(cexDex.IsWorthDoing);
        Assert.IsFalse(cexDex.IsWatchable);
        Assert.IsFalse(cexDex.IsNotAdvisable);
    }

    #endregion
}
