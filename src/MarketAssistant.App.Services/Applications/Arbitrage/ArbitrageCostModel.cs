using MarketAssistant.Applications.Market;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>资金费类机会的成本分析输入。</summary>
/// <param name="Kind">FundingSpread（两条永续腿）或 SpotPerpCarry（现货腿 + 永续空头腿）。</param>
/// <param name="GrossAnnualizedPercent">毛年化（%，按单腿名义本金）：跨所为高低费率差，期现为永续空头收取的年化资金费。</param>
/// <param name="FirstLegFeeBps">第一条腿单次吃单费率（bps）。</param>
/// <param name="SecondLegFeeBps">第二条腿单次吃单费率（bps）。</param>
/// <param name="CapitalUsd">计划投入的总本金（USD）。</param>
/// <param name="Leverage">永续腿杠杆倍数，必须大于 0。</param>
/// <param name="SmallerOpenInterestUsd">所涉永续合约中较小的持仓量（USD），用于容量粗估；未知为 null。</param>
/// <param name="IncomeLegHistory">收取资金费一侧（永续空头）所在场所近 7 天的已结算历史；未取得为 null。</param>
/// <param name="PayLegHistory">跨所结构中另一侧（永续多头）的历史；期现结构为 null。</param>
/// <param name="BasisPercent">永续标记价相对现货的基差（%），仅期现结构提供。</param>
/// <param name="EntrySpreadBps">跨所结构的入场价差（bps）：(做空侧标记价 − 做多侧标记价) ÷ 做多侧标记价。正值有利（高价卖、低价买），负值不利；未知或期现结构为 null。</param>
public sealed record FundingCarryInput(
    ArbitrageKind Kind,
    decimal GrossAnnualizedPercent,
    decimal FirstLegFeeBps,
    decimal SecondLegFeeBps,
    decimal CapitalUsd,
    decimal Leverage,
    decimal? SmallerOpenInterestUsd,
    FundingHistorySummary? IncomeLegHistory,
    FundingHistorySummary? PayLegHistory,
    decimal? BasisPercent,
    decimal? EntrySpreadBps = null);

/// <summary>CEX-DEX 价差的成本分析输入。</summary>
/// <param name="CexPrice">CEX 现货价（USD）。</param>
/// <param name="DexPrice">DEX 主池价（USD）。</param>
/// <param name="Chain">主池所在链（DexScreener 的链名，用于估算 gas）。</param>
/// <param name="CexTakerFeeBps">CEX 单次吃单费率（bps）。</param>
/// <param name="DexBuyTaxBps">代币买入税（bps），无税为 0。</param>
/// <param name="DexSellTaxBps">代币卖出税（bps），无税为 0。</param>
/// <param name="PoolLiquidityUsd">主池总流动性（USD，两侧合计）。</param>
/// <param name="NotionalUsd">单次成交额（USD）。</param>
public sealed record CexDexInput(
    decimal CexPrice,
    decimal DexPrice,
    string Chain,
    decimal CexTakerFeeBps,
    decimal DexBuyTaxBps,
    decimal DexSellTaxBps,
    decimal PoolLiquidityUsd,
    decimal NotionalUsd);

/// <summary>
/// 套利成本分解模型（纯计算，无 IO）：资金费类与 CEX-DEX 类共用一处，页面与告警展示的数字都来自这里。
/// 估算项（滑点、DEX 手续费档位、gas、提币费、容量、强平距离）都取保守的固定值并在页面标注“粗估”，
/// 不查订单簿、不查实时 gas，也不承诺收益——只给当前时点的净值。
/// </summary>
/// <remarks>
/// <b>bps 的基数一律是「产生收益的那条腿的名义本金」</b>：
/// 资金费只作用在永续腿上，所以期现结构的毛收益、成本与净值都按永续腿名义本金折算，
/// 现货腿的资金占用（全额）另见 <see cref="CostAnalysis.CapitalUsd"/>——它不进分母，
/// 否则同一个机会的净年化会被现货腿摊薄约 1/L 倍，真实可做的机会会被误判为净值不足。
/// </remarks>
public static class ArbitrageCostModel
{
    /// <summary>参考持有期（天）：资金费类的净值与净年化按它折算，一次性成本在更长持有期内会被摊薄。</summary>
    public const decimal ReferenceHoldingDays = 30m;

    /// <summary>每次成交、每条腿的价差与滑点估计（bps）。</summary>
    public const decimal SlippageBpsPerExecution = 2m;

    /// <summary>主流 AMM 池的手续费档位（bps）。DexScreener 不返回费率档位，按常见的 0.3% 档保守计。</summary>
    public const decimal DexSwapFeeBps = 30m;

    /// <summary>永续强平距离粗估时的维持保证金率（%）。</summary>
    public const decimal MaintenanceMarginPercent = 0.5m;

    /// <summary>CEX 买卖价差冲击：吃单要跨过一档价差，按名义本金的固定比例保守计（bps）。</summary>
    public const decimal CexSpreadImpactBps = 2m;

    /// <summary>容量粗估：单笔不超过较小一侧永续持仓量的 1%。</summary>
    public const decimal CapacityShareOfOpenInterest = 0.01m;

    private const decimal DaysPerYear = 365m;
    private const decimal BpsPerUnit = 10_000m;

    // 一笔 swap 的 gas 美元成本粗估，只用来说明量级；未收录的链取 DefaultGasUsd
    private const decimal DefaultGasUsd = 3m;

    // 一次提币的固定美元成本粗估（交易所提币费随链拥堵波动很大，取常见档位的偏高档）。
    // 未收录的链取 DefaultWithdrawalUsd：宁可高估。
    private const decimal DefaultWithdrawalUsd = 8m;

    private static readonly Dictionary<string, decimal> GasUsdByChain = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ethereum"] = 5m,
        ["bsc"] = 0.3m,
        ["base"] = 0.1m,
        ["arbitrum"] = 0.2m,
        ["optimism"] = 0.1m,
        ["polygon"] = 0.05m,
        ["avalanche"] = 0.2m,
        ["solana"] = 0.02m
    };

    private static readonly Dictionary<string, decimal> WithdrawalUsdByChain = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ethereum"] = 8m,
        ["bsc"] = 0.5m,
        ["base"] = 0.2m,
        ["arbitrum"] = 0.3m,
        ["optimism"] = 0.3m,
        ["polygon"] = 0.2m,
        ["avalanche"] = 0.5m,
        ["solana"] = 0.3m
    };

    /// <summary>
    /// 每 1 元计划本金撑起的永续腿名义本金：期现的现货腿要全额买入、只有永续腿占保证金（本金 = 名义 × (1 + 1/L)）；
    /// 跨所两条永续腿各占一半保证金（本金 = 2 × 名义 / L）。
    /// </summary>
    public static decimal NotionalPerCapital(ArbitrageKind kind, decimal leverage) =>
        kind == ArbitrageKind.SpotPerpCarry ? leverage / (leverage + 1) : leverage / 2;

    /// <summary>
    /// 资金费类机会：两条腿各开仓、平仓一次共四次吃单，加上同样次数的价差与滑点，折成一次性成本；
    /// 毛收益按当期年化费率外推到参考持有期。
    /// </summary>
    /// <remarks>
    /// <b>名义本金与资金占用是两个量</b>：<see cref="CostAnalysis.NotionalUsd"/> 是「产生资金费的那条腿」的名义本金，
    /// 也是所有 bps 的分母；<see cref="CostAnalysis.CapitalUsd"/> 是两条腿实际占用掉的资金。
    /// 期现结构中现货腿要全额买入、永续腿只占保证金，所以同样一笔本金撑起的永续名义本金比跨所结构小（杠杆大于 1 时 L/(L+1) &lt; L/2），
    /// 两者不能混用——混用会把期现的净年化按 1/(L+1) 摊薄，真实可做的机会被误判为净值不足；
    /// 也因此跨结构比较与排序要看按占用资金折算的 <see cref="CostAnalysis.CapitalNetBps"/>，而不是单腿名义的净值。
    /// </remarks>
    public static CostAnalysis AnalyzeFundingCarry(FundingCarryInput input)
    {
        var leverage = input.Leverage;
        var isSpotPerp = input.Kind == ArbitrageKind.SpotPerpCarry;

        // 永续腿的名义本金：它决定资金费收入，也决定所有 bps 的分母
        var notional = input.CapitalUsd * NotionalPerCapital(input.Kind, leverage);

        // 实际占用资金：模型是按「计划本金」拆出两条腿的规模，所以占用资金恒等于本金；
        // 把它显式写出来，是因为期现结构的永续名义本金比本金小（现货腿全额占用），
        // 用户需要知道准备多少钱、以及资金费作用在多大规模上。
        var capitalUsed = input.CapitalUsd;

        var feeBps = 2 * (input.FirstLegFeeBps + input.SecondLegFeeBps);
        var slippageBps = 4 * SlippageBpsPerExecution;
        var costs = new List<CostLine>
        {
            new("吃单手续费", feeBps, $"两条腿各开仓、平仓一次，共 4 次：2 × ({input.FirstLegFeeBps:0.##} + {input.SecondLegFeeBps:0.##}) bps"),
            new("价差与滑点", slippageBps, $"4 次成交 × {SlippageBpsPerExecution:0.##} bps（保守估计，未查订单簿）")
        };

        // 不利的入场价差是建仓即有的账面亏损（做空侧标记价低于做多侧），按一次性成本保守计入；
        // 有利的价差不计入收益——两所标记价的差不保证收敛，只作为事实展示
        if (input.EntrySpreadBps is < 0)
        {
            costs.Add(new CostLine(
                "入场价差（不利）", -input.EntrySpreadBps.Value,
                "做空侧标记价低于做多侧：建仓即处于不利价差，价差收敛要先吃掉它；也可能继续走阔，未计入"));
        }

        var costBps = costs.Sum(line => line.Bps);

        var grossBpsPerDay = input.GrossAnnualizedPercent * 100 / DaysPerYear;
        var grossBps = grossBpsPerDay * ReferenceHoldingDays;
        var netBps = grossBps - costBps;
        var netAnnualizedPercent = netBps / 100 * DaysPerYear / ReferenceHoldingDays;
        decimal? breakEvenDays = grossBpsPerDay > 0 ? costBps / grossBpsPerDay : null;

        var risks = new List<string>();
        var facts = new List<string>();

        AddLiquidationRisk(input, risks);
        risks.Add("两条腿分处不同账户或场所，资金不能互相抵用；保证金不足时只能先平掉另一条腿，出入金、风控限制与停机都会破坏对冲。");
        risks.Add("资金费率每个结算周期都会变化，这里的年化是按当期费率外推，不代表持有期内的实际收入。");

        AddHistory(input, risks, facts);

        if (input.BasisPercent is { } basis)
            facts.Add($"永续相对现货的基差 {basis:+0.00;-0.00;0.00}%：持有期内基差的变化会带来额外盈亏，不保证收敛，未计入净值。");

        if (input.EntrySpreadBps is { } entrySpread)
        {
            facts.Add(entrySpread >= 0
                ? $"入场价差 {entrySpread:+0.#;-0.#;0} bps：做空侧标记价不低于做多侧，价差回归时有利；两所标记价的差不保证收敛，未计入收益。"
                : $"入场价差 {entrySpread:0.#} bps（不利）：已按一次性成本计入上表，价差之后的变化仍是持有期内的额外盈亏。");
        }

        if (input.SmallerOpenInterestUsd is { } openInterest)
        {
            var capacity = openInterest * CapacityShareOfOpenInterest;
            facts.Add($"容量粗估：以较小一侧永续持仓量 ${openInterest:N0} 的 1% 计，单笔约 ${capacity:N0}（粗估，不是订单簿深度）。");
            if (notional > capacity)
                risks.Add($"名义本金 ${notional:N0} 超过粗估容量 ${capacity:N0}，实际成交冲击会比估算大。");
        }

        facts.Add(isSpotPerp
            ? $"名义本金 ${notional:N0} 按永续腿计（资金费只作用在这条腿上）：现货腿买入 ${notional:N0} + 永续腿保证金 ${notional / leverage:N0}，合计约 ${capitalUsed:N0}。"
            : $"名义本金 ${notional:N0} 为每条永续腿的大小（两条腿必须相等才对冲得住），两条腿合计占用保证金约 ${capitalUsed:N0}。");

        string? whyNotDirectly = null;
        if (netBps <= 0)
        {
            var costScope = costs.Count > 2 ? "四次手续费与滑点，加不利的入场价差" : "四次手续费与滑点";
            whyNotDirectly = breakEvenDays is { } days
                ? $"毛收益 {grossBps:0.#} bps 不足以覆盖一次性成本 {costBps:0.#} bps（{costScope}），按 {ReferenceHoldingDays:0} 天持有净值 {netBps:0.#} bps；需持有约 {days:0.#} 天才保本，而费率会随时变化。"
                : $"当前费率下毛收益不为正，持有期间每天都在亏损，还要承担 {costBps:0.#} bps 的一次性成本。";
        }

        return new CostAnalysis(
            notional,
            grossBps,
            costBps,
            costs,
            risks,
            facts,
            netAnnualizedPercent,
            breakEvenDays,
            whyNotDirectly,
            capitalUsed);
    }

    /// <summary>
    /// 强平距离：价格朝不利方向走多远会吃掉可用保证金（粗估，含维持保证金率）。
    /// 逐仓下约等于 <c>100 ÷ 杠杆 − 维持保证金率</c>；高杠杆时结果会很小但仍然是正数，
    /// <b>不要用 <c>Math.Max(0, …)</c> 截断</b>——那会把它显示成"价格变动 0% 就强平"，掩盖真实风险。
    /// </summary>
    private static void AddLiquidationRisk(FundingCarryInput input, List<string> risks)
    {
        var leverage = input.Leverage;
        var liquidationDistance = 100m / leverage - MaintenanceMarginPercent;

        risks.Add(input.Kind == ArbitrageKind.SpotPerpCarry
            ? $"永续空头腿按 {leverage:0.#}x 杠杆，价格上涨约 {liquidationDistance:0.##}% 就会被强平（粗估，含 {MaintenanceMarginPercent}% 维持保证金），强平后现货腿变成单边多头敞口。"
            : $"两条永续腿都按 {leverage:0.#}x 杠杆，单边行情约 {liquidationDistance:0.##}% 就会强平其中一条（上涨伤空头腿，下跌伤多头腿，粗估），强平后另一条腿失去对冲。");

        if (liquidationDistance <= 1m)
            risks.Add($"按 {leverage:0.#}x 杠杆，强平距离只剩约 {liquidationDistance:0.##}%，正常的价格波动就可能触发强平；建议降低杠杆或提高保证金。");
    }


    /// <summary>
    /// CEX-DEX 价差：往低价一侧买入、高价一侧卖出的一次性往返。成本 = CEX 吃单费 + DEX 池手续费 + DEX 价格冲击
    /// + CEX 价差冲击 + gas + 提币费（仅在 CEX 买入、提币上链的方向）+ 代币税；
    /// DEX 价格冲击按恒定乘积池估算（成交额 ÷ 单侧储备 = 2 × 成交额 ÷ 总流动性）。
    /// </summary>
    /// <remarks>
    /// 提币费与 CEX 侧价差冲击虽然小，但 CEX-DEX 的往返成本往往就卡在几十 bps 的量级上，
    /// 漏掉它们会让净值系统性偏乐观——这里一律取保守值计入 <see cref="CostAnalysis.CostBps"/>，
    /// 而不是只在风险提示里写一句"未计入"。
    /// </remarks>
    public static CostAnalysis AnalyzeCexDex(CexDexInput input)
    {
        var buyOnCex = input.DexPrice > input.CexPrice;
        var (buyPrice, sellPrice) = buyOnCex
            ? (input.CexPrice, input.DexPrice)
            : (input.DexPrice, input.CexPrice);
        var grossBps = (sellPrice - buyPrice) / buyPrice * BpsPerUnit;

        var impactBps = 2 * input.NotionalUsd / input.PoolLiquidityUsd * BpsPerUnit;
        var gasUsd = GasUsdByChain.GetValueOrDefault(input.Chain, DefaultGasUsd);
        var gasBps = gasUsd / input.NotionalUsd * BpsPerUnit;

        var costs = new List<CostLine>
        {
            new("CEX 吃单手续费", input.CexTakerFeeBps),
            new("CEX 价差冲击", CexSpreadImpactBps, "吃单跨一档价差的保守估计，未查订单簿"),
            new("DEX 池手续费", DexSwapFeeBps, "按常见的 0.3% 档保守计，DexScreener 不提供费率档位"),
            new("DEX 价格冲击", impactBps, $"按池流动性 ${input.PoolLiquidityUsd:N0} 粗估（恒定乘积池，集中流动性池的真实深度不同）")
        };

        // 提币费只在「从 CEX 提币到链上」这个方向发生；反向把代币充值进 CEX 不收费，不能计入成本
        var withdrawalUsd = WithdrawalUsdByChain.GetValueOrDefault(input.Chain, DefaultWithdrawalUsd);
        if (buyOnCex)
        {
            costs.Add(new CostLine(
                "提币费", withdrawalUsd / input.NotionalUsd * BpsPerUnit,
                $"{input.Chain} 链按 ${withdrawalUsd:0.##} 一次估算，交易所实际费率随拥堵波动"));
        }

        costs.Add(new CostLine("gas", gasBps, $"{input.Chain} 链按固定保守值 ${gasUsd:0.##} 估算，不是实时 gas 价"));

        // 在 DEX 卖出适用卖出税，在 DEX 买入适用买入税
        var taxBps = buyOnCex ? input.DexSellTaxBps : input.DexBuyTaxBps;
        if (taxBps > 0)
            costs.Add(new CostLine("代币买卖税", taxBps, "GoPlus 审计给出的税率"));

        var costBps = costs.Sum(line => line.Bps);
        var netBps = grossBps - costBps;

        string? whyNotDirectly = null;
        if (netBps <= 0)
        {
            var dominant = costs.MaxBy(line => line.Bps)!;
            whyNotDirectly = $"毛价差 {grossBps:0.#} bps，成本合计 {costBps:0.#} bps（其中{dominant.Label} {dominant.Bps:0.#} bps 最大），净值 {netBps:0.#} bps：价差小于往返成本，直接去套只会亏损。";
        }

        var transferNote = buyOnCex
            ? $"先从 CEX 提币到链上钱包，再到 DEX 卖出：转账需要数分钟，价差在转账期间可能消失；提币费已按 ${withdrawalUsd:0.##} 计入成本，最小提币额与到账确认时间不在估算内。"
            : "先在 DEX 买入，再把代币充值到 CEX 卖出：转账需要数分钟，价差在转账期间可能消失；充值本身不收费，但充值转账的 gas、最小充值额与确认时间不在估算内。";
        var risks = new List<string>
        {
            transferNote,
            "链上成交可能被 MEV 抢跑或夹击，实际滑点会比估算大；这不是原子套利，两侧价格都在变化。"
        };

        return new CostAnalysis(
            input.NotionalUsd,
            grossBps,
            costBps,
            costs,
            risks,
            [$"按单次成交额 ${input.NotionalUsd:N0} 估算；DEX 价格取 DexScreener 流动性最大的同名主池，已用 GoPlus 过滤蜜罐与高税代币。"],
            null,
            null,
            whyNotDirectly,
            input.NotionalUsd);
    }

    private static void AddHistory(FundingCarryInput input, List<string> risks, List<string> facts)
    {
        if (input.IncomeLegHistory is not { } income)
        {
            facts.Add("近 7 天资金费历史未取得，无法评估费率方向是否稳定。");
            return;
        }

        var history = DescribeHistory("收取侧", income);
        if (input.PayLegHistory is { } pay)
            history += "；" + DescribeHistory("支付侧", pay);
        facts.Add(history);

        // 跨所结构的收益是两侧费率之差：持续性看净利差累计，而不是单看收取侧
        if (input.Kind == ArbitrageKind.FundingSpread)
        {
            if (input.PayLegHistory is not { } payHistory)
            {
                facts.Add("支付侧近 7 天结算历史未取得，无法评估净利差是否稳定。");
                return;
            }

            var netCumulative = income.CumulativePercent - payHistory.CumulativePercent;
            if (netCumulative <= 0)
                risks.Add($"近 7 天净利差（收取侧 − 支付侧）累计 {netCumulative:+0.000;-0.000;0.000}%，不为正：当前的费率差没有持续性。");
            return;
        }

        if (income.NegativeCount > 0)
            risks.Add($"近 7 天收取资金费一侧有 {income.NegativeCount}/{income.SettlementCount} 次结算为负（当时反而要支付），费率方向并不稳定。");
        if (income.CumulativePercent <= 0)
            risks.Add("近 7 天收取资金费一侧的累计资金费不为正，当前的高费率没有持续性。");
    }

    private static string DescribeHistory(string side, FundingHistorySummary history) =>
        $"{side}近 7 天累计 {history.CumulativePercent:+0.000;-0.000;0.000}%（{history.SettlementCount} 次结算，{history.NegativeCount} 次为负）";
}
