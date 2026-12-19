using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利成本模型的固定输入测试：所有期望值都能用输入手算出来，页面与告警展示的数字都来自这一处。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ArbitrageCostModelTest
{
    private static FundingCarryInput Funding(
        ArbitrageKind kind = ArbitrageKind.FundingSpread,
        decimal grossAnnualizedPercent = 30m,
        decimal firstLegFeeBps = 5.5m,
        decimal secondLegFeeBps = 5.5m,
        decimal capitalUsd = 10_000m,
        decimal leverage = 2m,
        decimal? smallerOpenInterestUsd = null,
        FundingHistorySummary? incomeHistory = null,
        FundingHistorySummary? payHistory = null,
        decimal? basisPercent = null,
        decimal? entrySpreadBps = null) =>
        new(kind, grossAnnualizedPercent, firstLegFeeBps, secondLegFeeBps, capitalUsd, leverage,
            smallerOpenInterestUsd, incomeHistory, payHistory, basisPercent, entrySpreadBps);

    private static CexDexInput CexDex(
        decimal cexPrice = 100m,
        decimal dexPrice = 101m,
        string chain = "ethereum",
        decimal cexTakerFeeBps = 10m,
        decimal dexBuyTaxBps = 0m,
        decimal dexSellTaxBps = 0m,
        decimal poolLiquidityUsd = 2_000_000m,
        decimal notionalUsd = 10_000m) =>
        new(cexPrice, dexPrice, chain, cexTakerFeeBps, dexBuyTaxBps, dexSellTaxBps, poolLiquidityUsd, notionalUsd);

    [TestMethod]
    public void AnalyzeFundingCarry_CrossVenueSpread_DecomposesCostAndBreakEven()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding());

        Assert.AreEqual(10_000m, result.NotionalUsd, "跨所两条永续腿：本金 × 杠杆 ÷ 2 为每条腿的名义本金");
        Assert.AreEqual(10_000m, result.CapitalUsd, "占用资金就是计划本金");
        Assert.IsFalse(result.HasCapitalGap, "跨所结构的名义本金与占用资金一致");
        Assert.AreEqual("吃单手续费", result.Costs[0].Label);
        Assert.AreEqual(22m, result.Costs[0].Bps, "两条腿各开仓、平仓一次：2 × (5.5 + 5.5)");
        Assert.AreEqual("价差与滑点", result.Costs[1].Label);
        Assert.AreEqual(8m, result.Costs[1].Bps, "4 次成交 × 2 bps");
        Assert.AreEqual(30m, result.CostBps);

        // 30% 年化折成 30 天：30 × 100 / 365 × 30
        Assert.AreEqual(246.5753m, result.GrossBps, 0.0001m);
        Assert.AreEqual(216.5753m, result.NetBps, 0.0001m);
        Assert.AreEqual(26.35m, result.NetAnnualizedPercent!.Value, 0.0001m, "净年化 = 毛年化 − 一次性成本按 30 天折成的年化");
        Assert.AreEqual(3.65m, result.BreakEvenDays!.Value, 0.0001m, "保本天数 = 一次性成本 ÷ 每天毛收益");
        Assert.IsNull(result.WhyNotDirectly);
    }

    [TestMethod]
    public void AnalyzeFundingCarry_SpotPerp_NotionalIsThePerpLegBecauseFundingOnlyAppliesThere()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(
            kind: ArbitrageKind.SpotPerpCarry,
            grossAnnualizedPercent: 18.05m,
            firstLegFeeBps: 10m,
            secondLegFeeBps: 5.5m,
            basisPercent: 0.13m));

        Assert.AreEqual(6666.67m, result.NotionalUsd, 0.01m, "期现：现货腿全额占用，永续腿只占保证金，永续名义 = 本金 × L ÷ (L + 1)");
        Assert.AreEqual(10_000m, result.CapitalUsd, "占用资金仍是计划本金（现货全额 + 永续保证金）");
        Assert.IsTrue(result.HasCapitalGap, "期现的名意本金小于占用资金，页面必须分开说明");

        // 资金费只作用在永续腿：毛收益按永续名义本金算，不被现货全额占用摊薄
        Assert.AreEqual(148.3562m, result.GrossBps, 0.0001m, "18.05% 年化折 30 天");
        Assert.AreEqual(31m, result.Costs[0].Bps, "2 × (10 + 5.5)");
        Assert.AreEqual(39m, result.CostBps);
        Assert.AreEqual(109.3562m, result.NetBps, 0.0001m);
        Assert.AreEqual(13.305m, result.NetAnnualizedPercent!.Value, 0.0001m, "期现分母是永续腿名义本金，不按 1/(L+1) 摊薄");

        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("基差 +0.13%")), "基差只作事实说明，不计入净值");
        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("资金费只作用在这条腿上")), "要讲清名义本金与占用资金的差别");
        Assert.IsTrue(result.Risks[0].Contains("现货腿变成单边多头敞口"));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_UnfavorableEntrySpread_IsACostThatDelaysBreakEven()
    {
        // 做空侧标记价比做多侧低 12 bps：建仓即处于不利价差，价差收敛要先吃掉它
        var baseline = ArbitrageCostModel.AnalyzeFundingCarry(Funding());
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(entrySpreadBps: -12m));

        var spreadLine = result.Costs.Single(line => line.Label == "入场价差（不利）");
        Assert.AreEqual(12m, spreadLine.Bps);
        Assert.AreEqual(42m, result.CostBps, "30（手续费 + 滑点）+ 12（不利价差）");
        Assert.AreEqual(baseline.NetBps - 12m, result.NetBps, 0.0001m);
        Assert.AreEqual(5.11m, result.BreakEvenDays!.Value, 0.0001m, "保本天数 = 42 ÷ 8.2192 bps/天，比无价差的 3.65 天更晚");
        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("入场价差 -12 bps（不利）") && fact.Contains("已按一次性成本计入")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_UnfavorableEntrySpreadThatSwallowsTheProfit_ExplainsItInWhyNotDirectly()
    {
        // 30% 年化 30 天毛收益 246.6 bps，手续费滑点 30 bps，不利价差 250 bps 把它整个吃掉
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(entrySpreadBps: -250m));

        Assert.IsTrue(result.NetBps < 0);
        Assert.Contains("加不利的入场价差", result.WhyNotDirectly!);
    }

    [TestMethod]
    public void AnalyzeFundingCarry_FavorableEntrySpread_IsAFactNotAnIncome()
    {
        var baseline = ArbitrageCostModel.AnalyzeFundingCarry(Funding());
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(entrySpreadBps: 8m));

        Assert.AreEqual(baseline.CostBps, result.CostBps, "有利价差不减成本");
        Assert.AreEqual(baseline.NetBps, result.NetBps, "也不计入收益：两所标记价的差不保证收敛");
        Assert.HasCount(2, result.Costs);
        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("入场价差 +8 bps") && fact.Contains("未计入收益")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_WithoutAnEntrySpread_SaysNothingAboutIt()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding());

        Assert.IsFalse(result.Facts.Any(fact => fact.Contains("入场价差")));
        Assert.IsFalse(result.Costs.Any(line => line.Label.Contains("入场价差")));
    }

    [TestMethod]
    public void NotionalPerCapital_IsTheInverseOfTheCapitalNeededPerUnitOfPerpNotional()
    {
        Assert.AreEqual(1m, ArbitrageCostModel.NotionalPerCapital(ArbitrageKind.FundingSpread, 2m), "跨所：两条腿各占一半保证金，L=2 时名义 = 本金");
        Assert.AreEqual(1.5m, ArbitrageCostModel.NotionalPerCapital(ArbitrageKind.FundingSpread, 3m));
        Assert.AreEqual(2m / 3m, ArbitrageCostModel.NotionalPerCapital(ArbitrageKind.SpotPerpCarry, 2m), "期现：现货全额 + 永续保证金，L=2 时名义 = 本金 × 2/3");
        Assert.AreEqual(0.75m, ArbitrageCostModel.NotionalPerCapital(ArbitrageKind.SpotPerpCarry, 3m));
    }

    [TestMethod]
    public void CapitalNetBps_PutsSpotPerpAndCrossVenueOnTheSameCapitalBasis()
    {
        // 同样的毛年化与费用：单腿名义口径下两者净值（bps）一样，但期现占用同样的本金只撑起 2/3 的永续名义，投入本金回报更低
        var spread = ArbitrageCostModel.AnalyzeFundingCarry(Funding(kind: ArbitrageKind.FundingSpread));
        var carry = ArbitrageCostModel.AnalyzeFundingCarry(Funding(kind: ArbitrageKind.SpotPerpCarry));

        Assert.AreEqual(spread.NetBps, carry.NetBps, 0.0001m, "单腿名义口径下看不出差别：排序若用它，两者并列");
        Assert.AreEqual(spread.NetBps, spread.CapitalNetBps, 0.0001m, "跨所 L=2：名义本金 = 占用资金");
        Assert.AreEqual(carry.NetBps * 2m / 3m, carry.CapitalNetBps, 0.0001m);
        Assert.IsGreaterThan(carry.CapitalNetBps, spread.CapitalNetBps);

        Assert.AreEqual(spread.NetAnnualizedPercent, spread.CapitalNetAnnualizedPercent);
        Assert.AreEqual(carry.NetAnnualizedPercent!.Value * 2m / 3m, carry.CapitalNetAnnualizedPercent!.Value, 0.0001m);
        Assert.AreEqual(carry.NetBps / 10_000m * carry.NotionalUsd, carry.NetPnlUsd, 0.0001m, "净盈亏 = 净值 bps × 永续名义");
    }

    [TestMethod]
    public void CapitalNetBps_ForCexDex_EqualsTheNetValueAndHasNoAnnualizedFigure()
    {
        var result = ArbitrageCostModel.AnalyzeCexDex(CexDex(dexPrice: 101.5m, poolLiquidityUsd: 20_000_000m));

        Assert.AreEqual(result.NetBps, result.CapitalNetBps, 0.0001m, "CEX-DEX 的占用资金就是成交额");
        Assert.IsNull(result.CapitalNetAnnualizedPercent);
    }

    [TestMethod]
    public void AnalyzeFundingCarry_GrossBelowOneTimeCost_ExplainsWhyNotDirectly()
    {
        // 3% 年化：30 天毛收益约 24.7 bps，不够 30 bps 的一次性成本
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(grossAnnualizedPercent: 3m));

        Assert.IsTrue(result.NetBps < 0);
        Assert.AreEqual(36.5m, result.BreakEvenDays!.Value, 0.0001m);
        Assert.IsNotNull(result.WhyNotDirectly);
        Assert.Contains("不足以覆盖", result.WhyNotDirectly);
        Assert.Contains("36.5", result.WhyNotDirectly, "要写明需要持有多少天才保本");
    }

    [TestMethod]
    public void AnalyzeFundingCarry_NonPositiveFunding_HasNoBreakEvenAndSaysLosingEveryDay()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(grossAnnualizedPercent: -1m));

        Assert.IsNull(result.BreakEvenDays);
        Assert.IsNotNull(result.WhyNotDirectly);
        Assert.Contains("毛收益不为正", result.WhyNotDirectly);
    }

    [TestMethod]
    public void AnalyzeFundingCarry_SpotPerpNegativeSettlementsInHistory_WarnsFundingFlipsNegative()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(
            kind: ArbitrageKind.SpotPerpCarry,
            incomeHistory: new FundingHistorySummary(0.03m, 21, 2)));

        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("2/21") && risk.Contains("方向并不稳定")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("累计资金费不为正")));
        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("收取侧近 7 天累计 +0.030%")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_SpotPerpNonPositiveCumulativeHistory_WarnsHighRateIsNotSustained()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(
            kind: ArbitrageKind.SpotPerpCarry, incomeHistory: new FundingHistorySummary(-0.01m, 21, 0)));

        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("累计资金费不为正")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("次结算为负")), "没有负结算时不应编造翻负次数");
    }

    [TestMethod]
    public void AnalyzeFundingCarry_CrossVenueWithBothHistories_DescribesBothSidesAndJudgesTheNetSpread()
    {
        // 收取侧 7 天里有 2 次为负，但净利差（0.03 − 0.01）为正：事实里并列两侧，不再对单侧报"方向不稳定"
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(
            incomeHistory: new FundingHistorySummary(0.03m, 21, 2),
            payHistory: new FundingHistorySummary(0.01m, 168, 0)));

        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("收取侧近 7 天累计 +0.030%") && fact.Contains("支付侧近 7 天累计 +0.010%")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("净利差")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("方向并不稳定")), "跨所的收益是两侧之差，单侧的翻负次数不单独当风险");
    }

    [TestMethod]
    public void AnalyzeFundingCarry_CrossVenueNetSpreadNotPositive_WarnsTheRateGapIsNotSustained()
    {
        // 收取侧累计 +0.03%，看上去不错；但支付侧累计 +0.05%，净利差 −0.02%
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(
            incomeHistory: new FundingHistorySummary(0.03m, 21, 0),
            payHistory: new FundingHistorySummary(0.05m, 21, 0)));

        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("净利差") && risk.Contains("-0.020%") && risk.Contains("没有持续性")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_CrossVenueWithoutPayHistory_SaysTheNetSpreadCannotBeJudged()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(incomeHistory: new FundingHistorySummary(0.03m, 21, 0)));

        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("支付侧近 7 天结算历史未取得")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("净利差")), "没有支付侧历史就算不出净利差，不能凭收取侧单边下结论");
    }

    [TestMethod]
    public void AnalyzeFundingCarry_HistoryUnavailable_SaysSoInsteadOfPretendingStable()
    {
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding());

        Assert.IsTrue(result.Facts.Any(fact => fact.Contains("未取得")));
        Assert.IsFalse(result.Risks.Any(risk => risk.Contains("次结算为负")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_NotionalAboveRoughCapacity_AddsCapacityRisk()
    {
        var tight = ArbitrageCostModel.AnalyzeFundingCarry(Funding(smallerOpenInterestUsd: 500_000m));
        var roomy = ArbitrageCostModel.AnalyzeFundingCarry(Funding(smallerOpenInterestUsd: 5_000_000m));

        Assert.IsTrue(tight.Facts.Any(fact => fact.Contains("容量粗估") && fact.Contains("$5,000")), "较小持仓量的 1%");
        Assert.IsTrue(tight.Risks.Any(risk => risk.Contains("超过粗估容量")));
        Assert.IsTrue(roomy.Facts.Any(fact => fact.Contains("$50,000")));
        Assert.IsFalse(roomy.Risks.Any(risk => risk.Contains("超过粗估容量")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_LiquidationDistanceFollowsLeverage()
    {
        var twoTimes = ArbitrageCostModel.AnalyzeFundingCarry(Funding(leverage: 2m));
        var tenTimes = ArbitrageCostModel.AnalyzeFundingCarry(Funding(leverage: 10m));
        var twoHundredTimes = ArbitrageCostModel.AnalyzeFundingCarry(Funding(leverage: 200m));

        Assert.Contains("49.5%", twoTimes.Risks[0], "100 ÷ 2 − 0.5 个百分点维持保证金");
        Assert.Contains("9.5%", tenTimes.Risks[0]);
        Assert.IsFalse(twoTimes.Risks.Any(risk => risk.Contains("建议降低杠杆")), "2 倍杠杆不需要额外警告");
        Assert.IsFalse(tenTimes.Risks.Any(risk => risk.Contains("建议降低杠杆")));
    }

    [TestMethod]
    public void AnalyzeFundingCarry_VeryHighLeverage_DoesNotClampLiquidationDistanceToZero()
    {
        // 200 倍：100 ÷ 200 − 0.5 = 0%，真实含义是"几乎立刻强平"，不能被截断成 0 而看不出危险
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(leverage: 200m));

        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("建议降低杠杆或提高保证金")),
            "强平距离小于 1 个百分点时必须显式警告");
        Assert.IsFalse(result.Risks[0].Contains("约 0% 就会被强平（粗估，含 0.5% 维持保证金），强平后现货腿"), "不允许把 0 当成正常的距离展示");
    }

    [TestMethod]
    public void AnalyzeFundingCarry_UnreasonablyHighLeverage_StillReportsTheRealDistance()
    {
        // 400 倍时 100 ÷ 400 = 0.25%，减掉 0.5% 维持保证金后为负：说明这条腿本来就撑不住，
        // 仍要按实际值给出，不能 Math.Max(0, …) 掩盖成"0%"
        var result = ArbitrageCostModel.AnalyzeFundingCarry(Funding(leverage: 400m));

        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("-0.25%")),
            "负的强平距离说明可用保证金不足维持保证金本身，必须如实显示");
        Assert.IsTrue(result.Risks.Any(risk => risk.Contains("建议降低杠杆或提高保证金")));
    }

    [TestMethod]
    public void AnalyzeCexDex_DexPriceHigher_BuysOnCexAndNegativeNetExplainsDominantCost()
    {
        var result = ArbitrageCostModel.AnalyzeCexDex(CexDex());

        Assert.AreEqual(100m, result.GrossBps, 0.0001m);
        Assert.AreEqual("CEX 吃单手续费", result.Costs[0].Label);
        Assert.AreEqual(10m, result.Costs[0].Bps);
        Assert.AreEqual("CEX 价差冲击", result.Costs[1].Label);
        Assert.AreEqual(2m, result.Costs[1].Bps, "吃单跨一档价差的保守估计");
        Assert.AreEqual("DEX 池手续费", result.Costs[2].Label);
        Assert.AreEqual(30m, result.Costs[2].Bps, "DEX 池手续费按 0.3% 档");
        Assert.AreEqual("DEX 价格冲击", result.Costs[3].Label);
        Assert.AreEqual(100m, result.Costs[3].Bps, 0.0001m, "价格冲击 = 2 × 成交额 ÷ 池流动性 = 2 × 10,000 ÷ 2,000,000");
        Assert.AreEqual("提币费", result.Costs[4].Label);
        Assert.AreEqual(8m, result.Costs[4].Bps, 0.0001m, "以太坊提币约 $8，折成 $10,000 成交额的 8 bps（$8 ÷ $10,000 = 0.08% = 8 bps）");
        Assert.AreEqual("gas", result.Costs[5].Label);
        Assert.AreEqual(5m, result.Costs[5].Bps, 0.0001m, "以太坊一笔 swap 约 $5 gas，折成 $10,000 成交额的 5 bps");
        Assert.AreEqual(155m, result.CostBps, 0.0001m, "10 + 2 + 30 + 100 + 8 + 5");
        Assert.AreEqual(-55m, result.NetBps, 0.0001m);
        Assert.IsNull(result.NetAnnualizedPercent, "CEX-DEX 是一次性往返，没有年化");
        Assert.IsNotNull(result.WhyNotDirectly);
        Assert.Contains("DEX 价格冲击 100", result.WhyNotDirectly, "要点名最大的那项成本");
        Assert.Contains("价差小于往返成本", result.WhyNotDirectly);
        Assert.Contains("先从 CEX 提币", result.Risks[0]);
        Assert.Contains("提币费已按 $8", result.Risks[0], "提币费必须进成本，不能只在提示里说“未计入”");
    }

    [TestMethod]
    public void AnalyzeCexDex_DeepPool_NetPositiveHasNoWhyNotDirectly()
    {
        var result = ArbitrageCostModel.AnalyzeCexDex(CexDex(dexPrice: 101.5m, poolLiquidityUsd: 20_000_000m));

        Assert.AreEqual(150m, result.GrossBps, 0.0001m);
        // 10 + 2 + 30 + DEX 冲击 1 + 提币 8 + gas 5
        Assert.AreEqual(65m, result.CostBps, 0.0001m);
        Assert.AreEqual(85m, result.NetBps, 0.0001m);
        Assert.IsNull(result.WhyNotDirectly);
    }

    [TestMethod]
    public void AnalyzeCexDex_DexPriceLower_BuysOnDexAndOnlyBuyTaxApplies()
    {
        var result = ArbitrageCostModel.AnalyzeCexDex(CexDex(
            cexPrice: 100m, dexPrice: 98m, dexBuyTaxBps: 200m, dexSellTaxBps: 999m, poolLiquidityUsd: 20_000_000m));

        Assert.AreEqual(204.0816m, result.GrossBps, 0.0001m, "价差以较低的买入价为基数");
        var tax = result.Costs.Single(line => line.Label == "代币买卖税");
        Assert.AreEqual(200m, tax.Bps, "在 DEX 买入只付买入税，卖出税在 CEX 一侧不适用");
        Assert.Contains("先在 DEX 买入", result.Risks[0]);
    }

    [TestMethod]
    public void AnalyzeCexDex_DexPriceLower_DoesNotChargeAWithdrawalFeeForDepositingIntoTheCex()
    {
        // 在 DEX 买入、把代币充值到 CEX 卖出：提币费只在「从 CEX 提币上链」的方向发生，充值不收费
        var reverse = ArbitrageCostModel.AnalyzeCexDex(CexDex(cexPrice: 100m, dexPrice: 98m, poolLiquidityUsd: 20_000_000m));
        var forward = ArbitrageCostModel.AnalyzeCexDex(CexDex(cexPrice: 100m, dexPrice: 102m, poolLiquidityUsd: 20_000_000m));

        Assert.IsFalse(reverse.Costs.Any(line => line.Label == "提币费"));
        Assert.IsTrue(forward.Costs.Any(line => line.Label == "提币费"), "正向（CEX 买入、提币上链）仍然计提币费");
        // 10 + 2 + 30 + 价格冲击 10 + gas 5：比正向少了 8 bps 提币费
        Assert.AreEqual(57m, reverse.CostBps, 0.0001m);
        Assert.AreEqual(65m, forward.CostBps, 0.0001m, "正向 = 反向 + 提币费 8，价格冲击同为 10 bps");
        Assert.Contains("充值本身不收费", reverse.Risks[0]);
        Assert.DoesNotContain("提币费已按", reverse.Risks[0], "没计入的东西不能说成已计入");
    }

    [TestMethod]
    public void AnalyzeCexDex_ChainGasTableAndUnknownChainDefault()
    {
        var solana = ArbitrageCostModel.AnalyzeCexDex(CexDex(chain: "solana"));
        var unknown = ArbitrageCostModel.AnalyzeCexDex(CexDex(chain: "someunknownchain"));

        Assert.AreEqual(0.02m, solana.Costs.Single(line => line.Label == "gas").Bps, 0.0001m);
        Assert.AreEqual(3m, unknown.Costs.Single(line => line.Label == "gas").Bps, 0.0001m, "未收录的链取保守默认值 $3");
        Assert.AreEqual(0.3m, solana.Costs.Single(line => line.Label == "提币费").Bps, 0.0001m);
        Assert.AreEqual(8m, unknown.Costs.Single(line => line.Label == "提币费").Bps, 0.0001m, "未收录的链取偏高的保守值 $8");
    }
}
