namespace MarketAssistant.Applications.Arbitrage;

/// <summary>机会类型：跨场所永续对冲、现货加永续对冲、CEX 与 DEX 的价差。</summary>
public enum ArbitrageKind
{
    FundingSpread,

    SpotPerpCarry,

    CexDexSpread
}

public static class ArbitrageKindExtensions
{
    public static string ToText(this ArbitrageKind kind) => kind switch
    {
        ArbitrageKind.FundingSpread => "跨所费率差",
        ArbitrageKind.SpotPerpCarry => "现货 + 永续",
        _ => "CEX-DEX 价差"
    };
}

/// <summary>机会里的一条永续腿：场所与该场所的合约名（如 Binance / BTCUSDT、Hyperliquid / kPEPE）。</summary>
public sealed record OpportunityLeg(string Venue, string Contract);

/// <summary>成本分解的一行，bps 以产生收益那条腿的名义本金为基数（1 bps = 0.01%）。</summary>
public sealed record CostLine(string Label, decimal Bps, string Note = "")
{
    public string BpsText => $"{Bps:0.##} bps";
}

/// <summary>
/// 一次成本分析的结果。资金费类的净值按参考持有期折算并给出保本天数；
/// CEX-DEX 类是一次性往返，净值为负时在 <see cref="WhyNotDirectly"/> 写明原因。
/// </summary>
/// <param name="NotionalUsd">产生收益的那条腿的名义本金，也是 <see cref="GrossBps"/> / <see cref="CostBps"/> 的分母。</param>
/// <param name="CapitalUsd">两条腿实际占用的资金（现货全额 + 永续保证金，或两条永续的保证金）。</param>
public sealed record CostAnalysis(
    decimal NotionalUsd,
    decimal GrossBps,
    decimal CostBps,
    IReadOnlyList<CostLine> Costs,
    IReadOnlyList<string> Risks,
    IReadOnlyList<string> Facts,
    decimal? NetAnnualizedPercent,
    decimal? BreakEvenDays,
    string? WhyNotDirectly,
    decimal CapitalUsd)
{
    public decimal NetBps => GrossBps - CostBps;

    /// <summary>参考持有期内的净盈亏（USD）：净值（bps）按产生收益那条腿的名义本金折算。</summary>
    public decimal NetPnlUsd => NetBps / 10_000m * NotionalUsd;

    /// <summary>
    /// 投入本金回报（bps）：净盈亏 ÷ 两条腿实际占用的资金。不同结构的名义本金不同（期现的现货腿全额占资金），
    /// <see cref="NetBps"/> 的基数是各自的单腿名义，跨结构比较与排序要用它。
    /// </summary>
    public decimal CapitalNetBps => CapitalUsd > 0 ? NetPnlUsd / CapitalUsd * 10_000m : 0m;

    /// <summary>按占用资金折算的扣费后年化（%）：单腿名义口径的年化 × 名义本金 ÷ 占用资金；没有年化的 CEX-DEX 为 null。</summary>
    public decimal? CapitalNetAnnualizedPercent =>
        NetAnnualizedPercent is { } annualized && CapitalUsd > 0 ? annualized * NotionalUsd / CapitalUsd : null;

    /// <summary>占用资金与名义本金的差异说明：两者不等时页面要讲清楚，避免用户按名义本金准备资金。</summary>
    public bool HasCapitalGap => CapitalUsd != NotionalUsd;
}

/// <summary>雷达观察到的一个机会（含净值为负的，用来解释为什么不能直接套）。只读观察，不是交易建议。</summary>
public sealed class ArbitrageOpportunity
{
    public required ArbitrageKind Kind { get; init; }

    public required string Symbol { get; init; }

    /// <summary>腿的组合描述，同一机会在多次扫描间保持不变，作为告警标题与边沿触发的键。</summary>
    public required string Structure { get; init; }

    /// <summary>一句话说明两条腿与当前价差/费率。</summary>
    public required string Summary { get; init; }

    public required CostAnalysis Analysis { get; init; }

    /// <summary>本机会用到的数据来源，页面标注。</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>资金费类的收取侧（永续空头腿）；资金费类必有，CEX-DEX 没有。机会战绩据此核对已结算费率，不解析 <see cref="Structure"/>。</summary>
    public OpportunityLeg? IncomeLeg { get; init; }

    /// <summary>跨所结构的支付侧（永续多头腿）；期现结构的多头腿是现货，没有。</summary>
    public OpportunityLeg? PayLeg { get; init; }

    /// <summary>
    /// 机会结论（决策层）：值得做 / 可观察 / 不建议，附持续性、保本天数与主要风险。
    /// 只对资金费类求值——CEX-DEX 是单次往返，没有可核对的结算流水，为 null。
    /// </summary>
    public ArbitrageVerdict? Verdict { get; init; }

    public string Key => $"{Kind}:{Symbol}:{Structure}";

    public bool IsFunding => Kind != ArbitrageKind.CexDexSpread;

    /// <summary>是否有结论档位：只有资金费类机会求值，CEX-DEX 是单次往返，为 null。</summary>
    public bool HasVerdict => Verdict is not null;

    /// <summary>结论档位互斥的三态，供机会行直接挂标签，页面不重算判定。</summary>
    public bool IsWorthDoing => Verdict?.IsWorthDoing == true;

    public bool IsWatchable => Verdict?.Level == ArbitrageVerdictLevel.Watchable;

    public bool IsNotAdvisable => Verdict?.IsNotAdvisable == true;

    public bool IsNetPositive => Analysis.NetBps > 0;

    public string KindText => Kind.ToText();

    /// <summary>
    /// 主数字。资金费类写「扣费后年化」而不是「净年化」：净值只扣了手续费与滑点估算，
    /// 没有扣基差漂移、资金费翻转与实付滑点，写成"净"会被读成"实际到手"。
    /// </summary>
    public string HeadlineText => Analysis.NetAnnualizedPercent is { } annualized
        ? $"扣费后年化 {annualized:+0.0;-0.0;0.0}%"
        : $"毛价差 {Analysis.GrossBps:0} bps";

    public string SubHeadlineText => IsFunding
        ? Analysis.BreakEvenDays is { } days ? $"保本约 {days:0.#} 天" : "毛收益不为正，无法保本"
        : $"扣费后 {Analysis.NetBps:+0;-0;0} bps（毛价差 {Analysis.GrossBps:0} − 成本 {Analysis.CostBps:0}）";

    /// <summary>
    /// 按投入本金折算的回报（资金费类才有）。主数字的年化以单腿名义本金为基数，期现与跨所的名义本金不同，
    /// 两者并排给出才能跨结构比较；排序也按它。
    /// </summary>
    public string CapitalRoeText => Analysis.CapitalNetAnnualizedPercent is { } annualized
        ? $"按投入本金约 ${Analysis.CapitalUsd:N0} 计：{ArbitrageCostModel.ReferenceHoldingDays:0} 天净盈亏 {Analysis.NetPnlUsd:+#,0.##;-#,0.##;0} USD，年化 {annualized:+0.0;-0.0;0.0}%"
        : string.Empty;

    public bool HasCapitalRoe => Analysis.CapitalNetAnnualizedPercent is not null;

    /// <summary>名义本金与占用资金分开写：期现结构两者差一个杠杆倍数，混写会让用户少准备资金。</summary>
    public string NotionalText => Analysis.HasCapitalGap
        ? $"永续腿名义本金 ${Analysis.NotionalUsd:N0}，两腿合计占用资金约 ${Analysis.CapitalUsd:N0}"
        : $"名义本金 ${Analysis.NotionalUsd:N0}（两腿合计占用约 ${Analysis.CapitalUsd:N0}）";

    public string SourcesText => "数据来源：" + string.Join("、", Sources);

    public bool HasWhyNotDirectly => Analysis.WhyNotDirectly is not null;

    public string WhyNotDirectlyText => $"为什么不能直接套：{Analysis.WhyNotDirectly}";

    /// <summary>成本分解下方的一行合计：毛值 − 成本 = 净值（bps，以产生收益那条腿的名义本金为基数）。</summary>
    public string TotalsText =>
        $"{(IsFunding ? $"{ArbitrageCostModel.ReferenceHoldingDays:0} 天持有的毛收益" : "毛价差")} {Analysis.GrossBps:0.#} bps" +
        $" − 成本 {Analysis.CostBps:0.#} bps = 净 {Analysis.NetBps:+0.#;-0.#;0} bps";
}

/// <summary>
/// 单个稳定币的锚定状态。价格取 DefiLlama，交易所报价（相对 USDT）作为第二来源，两者可能不一致。
/// </summary>
public sealed record StablecoinStatus(
    string Symbol,
    string Name,
    decimal PriceUsd,
    decimal DeviationPercent,
    bool IsDepegged,
    decimal? VenuePrice,
    decimal CirculatingUsd)
{
    public string PriceText => $"${PriceUsd:0.0000}";

    public string DeviationText => $"{DeviationPercent:+0.00;-0.00;0.00}%";

    public string VenueText => VenuePrice is { } price ? $"币安 {Symbol}/USDT {price:0.0000}" : "无币安报价";

    public string CirculatingText => $"流通 ${CirculatingUsd / 1_000_000_000m:0.00}B";

    public string StatusText => IsDepegged ? "脱锚" : "正常";
}

/// <summary>某个数据来源本次扫描的可用性。故障只降级该来源，其余来源照常展示。</summary>
public sealed record RadarSourceStatus(string Name, string? Error)
{
    public bool IsAvailable => Error is null;
}

/// <summary>一次完整扫描的结果。</summary>
public sealed class RadarSnapshot
{
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>本次扫描的币种范围。</summary>
    public required IReadOnlyList<string> Symbols { get; init; }

    public required IReadOnlyList<ArbitrageOpportunity> Opportunities { get; init; }

    /// <summary>
    /// 可执行替代：理论最优对不能直接对冲（场所没配置、千倍合约）时，按已配置的场所算出的最优对。
    /// 只用于展示与对冲入口，不进告警与机会战绩。
    /// </summary>
    public IReadOnlyList<ArbitrageOpportunity> ExecutableAlternatives { get; init; } = [];

    public required IReadOnlyList<StablecoinStatus> Stablecoins { get; init; }

    public required IReadOnlyList<RadarSourceStatus> Sources { get; init; }
}
