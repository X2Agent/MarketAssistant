using MarketAssistant.Applications.Market;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>机会的结论档位。三档互斥，判定只写在 <see cref="ArbitrageVerdict.Evaluate"/> 一处。</summary>
public enum ArbitrageVerdictLevel
{
    /// <summary>净值为正，且持续性、容量两项都过关。仍然只是粗估，不是收益承诺。</summary>
    WorthDoing,

    /// <summary>净值为正，但持续性或容量有短板：可以做，但需要先确认那条短板。</summary>
    Watchable,

    /// <summary>净值为负：直接去套只会亏损。</summary>
    NotAdvisable
}

/// <summary>
/// 一条机会的结论：档位 + 一句话理由 + 持续性依据 + 保本天数 + 最主要的风险。
/// 全部字段由纯函数算出，页面只展示不重算。
/// </summary>
/// <param name="Level">结论档位。</param>
/// <param name="HeadlineText">一句话结论，直接给用户看。</param>
/// <param name="ReasonText">为什么是这个档位（点数说明短板在哪）。</param>
/// <param name="SustainabilityText">持续性：用**已结算**历史说明费率方向是否站得住，不是当期费率外推。</param>
/// <param name="BreakEvenText">保本天数；毛收益不为正时说明无法保本。</param>
/// <param name="MainRiskText">最主要的风险（优先取强平相关的那条）。</param>
/// <param name="CapacityText">容量判断：名义本金与粗估容量的关系。</param>
public sealed record ArbitrageVerdict(
    ArbitrageVerdictLevel Level,
    string HeadlineText,
    string ReasonText,
    string SustainabilityText,
    string BreakEvenText,
    string MainRiskText,
    string CapacityText)
{
    public bool IsWorthDoing => Level == ArbitrageVerdictLevel.WorthDoing;

    public bool IsNotAdvisable => Level == ArbitrageVerdictLevel.NotAdvisable;

    /// <summary>近 7 天收取侧出现反转的次数占比上限：超过这条线说明"高费率"只是当期噪声。</summary>
    public const double MaxFlipRatio = 1d / 3d;
}

/// <summary>
/// 机会结论的求值（纯计算，无 IO）：把"扣完成本还值不值得做"从散落的数字变成一句结论。
/// </summary>
/// <remarks>
/// <b>持续性必须用已结算历史，不能用当期费率外推</b>：当期费率只是"下一次结算的预测值"，
/// 一个 200% 年化的瞬时读数可能下一期就翻转成负的；只有近 7 天的实际结算流水才说明方向是否站得住。
/// 历史取不到时按"无法确认"处理（不判为值得做），而不是默认当作稳定。
/// <para>
/// <b>跨所结构看净利差，不看单侧</b>：收益是「收取侧费率 − 支付侧费率」，只看收取侧会把支付侧很贵的组合判成稳定（假阳性），
/// 也会把两侧费率都为负、净利差其实为正的组合判成没有持续性（假阴性）。净利差取两侧近 7 天累计之差；
/// 两侧结算周期不同、汇总里没有逐次序列，净利差的翻转次数算不出来，所以跨所只判累计方向。
/// </para>
/// </remarks>
public static class ArbitrageVerdictEvaluator
{
    /// <summary>求值一条资金费类机会。</summary>
    /// <param name="kind">机会类型：跨所结构要求两侧历史都取到才能判断持续性，期现结构只看收取侧。</param>
    /// <param name="analysis">成本分解结果（净值、保本天数、风险与容量事实都在里面）。</param>
    /// <param name="incomeLegHistory">收取侧近 7 天已结算汇总；未取得为 null（无法确认持续性）。</param>
    /// <param name="payLegHistory">跨所结构支付侧近 7 天已结算汇总；期现结构不适用，跨所结构未取得为 null（无法确认持续性）。</param>
    public static ArbitrageVerdict Evaluate(
        ArbitrageKind kind, CostAnalysis analysis, FundingHistorySummary? incomeLegHistory, FundingHistorySummary? payLegHistory = null)
    {
        var isSpread = kind == ArbitrageKind.FundingSpread;
        var sustainability = isSpread
            ? DescribeSpreadSustainability(incomeLegHistory, payLegHistory)
            : DescribeSustainability(incomeLegHistory);
        var breakEven = analysis.BreakEvenDays is { } days
            ? $"保本约 {days:0.#} 天（按当期年化外推，费率一变就失效）"
            : "毛收益不为正，持有期间每天都在亏损，无法保本";
        var capacity = DescribeCapacity(analysis);
        var mainRisk = MainRisk(analysis);

        if (analysis.NetBps <= 0)
        {
            return new ArbitrageVerdict(
                ArbitrageVerdictLevel.NotAdvisable,
                "不建议",
                $"毛收益 {analysis.GrossBps:0.#} bps 不足以覆盖一次性成本 {analysis.CostBps:0.#} bps，净值 {analysis.NetBps:0.#} bps。",
                sustainability,
                breakEven,
                mainRisk,
                capacity);
        }

        var reasons = new List<string>();
        if (PersistenceShortfall(isSpread, incomeLegHistory, payLegHistory) is { } shortfall)
            reasons.Add(shortfall);

        if (IsOverCapacity(analysis))
            reasons.Add("名义本金超过粗估容量，实际成交冲击会比估算大");

        if (reasons.Count == 0)
        {
            return new ArbitrageVerdict(
                ArbitrageVerdictLevel.WorthDoing,
                "值得做",
                $"净值 {analysis.NetBps:0.#} bps 为正，近 7 天费率方向站得住，名义本金也在粗估容量之内。",
                sustainability,
                breakEven,
                mainRisk,
                capacity);
        }

        return new ArbitrageVerdict(
            ArbitrageVerdictLevel.Watchable,
            "可观察",
            $"净值 {analysis.NetBps:0.#} bps 为正，但：{string.Join("；", reasons)}。",
            sustainability,
            breakEven,
            mainRisk,
            capacity);
    }

    /// <summary>名义本金是否超过"较小一侧持仓量的 1%"这条粗估容量线（与成本模型同口径）。</summary>
    internal static bool IsOverCapacity(CostAnalysis analysis) =>
        analysis.Facts.Any(fact => fact.StartsWith("容量粗估", StringComparison.Ordinal))
        && analysis.Risks.Any(risk => risk.Contains("超过粗估容量", StringComparison.Ordinal));

    /// <summary>持续性的短板说明；null 表示持续性过关。跨所结构两侧历史缺一不可，并按净利差累计方向判断。</summary>
    private static string? PersistenceShortfall(bool isSpread, FundingHistorySummary? income, FundingHistorySummary? pay)
    {
        const string unknown = "近 7 天结算历史未取得，无法确认费率是否稳定";
        if (income is null)
            return unknown;

        if (isSpread)
        {
            if (pay is null)
                return unknown;

            return income.CumulativePercent - pay.CumulativePercent <= 0
                ? "近 7 天净利差（收取侧 − 支付侧）累计不为正，当前的费率差没有持续性"
                : null;
        }

        if (income.CumulativePercent <= 0)
            return "近 7 天收取侧累计不为正，当前的高费率没有持续性";

        return income.SettlementCount > 0 && (double)income.NegativeCount / income.SettlementCount > ArbitrageVerdict.MaxFlipRatio
            ? $"近 7 天收取侧有 {income.NegativeCount}/{income.SettlementCount} 次结算为负，方向不稳定"
            : null;
    }

    private static string DescribeSpreadSustainability(FundingHistorySummary? income, FundingHistorySummary? pay) =>
        income is null || pay is null
            ? "持续性未知：近 7 天结算历史未取得（收取侧与支付侧缺一不可），当期费率只是下一次结算的预测值，不能据此认为稳定。"
            : $"持续性：近 7 天净利差（收取侧 − 支付侧）累计 {income.CumulativePercent - pay.CumulativePercent:+0.000;-0.000;0.000}%"
              + $"（收取侧 {income.CumulativePercent:+0.000;-0.000;0.000}%、支付侧 {pay.CumulativePercent:+0.000;-0.000;0.000}%）；"
              + "两侧结算周期不同，只判累计方向，不统计翻转次数。";

    private static string DescribeSustainability(FundingHistorySummary? history) =>
        history is null
            ? "持续性未知：近 7 天结算历史未取得，当期费率只是下一次结算的预测值，不能据此认为稳定。"
            : $"持续性：近 7 天收取侧累计 {history.CumulativePercent:+0.000;-0.000;0.000}%，"
              + $"{history.SettlementCount} 次结算中 {history.NegativeCount} 次为负"
              + (history.NegativeCount == 0 ? "（方向未翻转）。" : "。");

    private static string DescribeCapacity(CostAnalysis analysis)
    {
        var capacityFact = analysis.Facts.FirstOrDefault(fact => fact.StartsWith("容量粗估", StringComparison.Ordinal));
        return capacityFact ?? "容量未知：持仓量数据不足，无法估算单笔可承受的规模。";
    }

    /// <summary>
    /// 最主要的风险：优先取强平相关的一条（那是最可能让人亏损离场的），
    /// 没有强平提示时退回第一条风险；两者都没有时给出通用的对冲失败提示。
    /// </summary>
    private static string MainRisk(CostAnalysis analysis)
    {
        var liquidation = analysis.Risks.FirstOrDefault(risk => risk.Contains("强平", StringComparison.Ordinal));
        if (liquidation is not null)
            return liquidation;

        return analysis.Risks.FirstOrDefault() ?? "两条腿中任一腿失败都会留下单边敞口，执行前需确认能同步成交。";
    }
}
