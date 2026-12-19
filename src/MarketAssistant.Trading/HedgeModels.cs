using System.ComponentModel;

namespace MarketAssistant.Trading.Models;

/// <summary>
/// 对冲类型。取值会持久化，新增只追加。
/// </summary>
public enum HedgeKind
{
    /// <summary>跨所资金费差：做空资金费高的永续，做多资金费低的永续。</summary>
    [Description("跨所资金费差")]
    FundingSpread = 0,

    /// <summary>期现套利：买入币安现货，同时做空永续收取资金费。</summary>
    [Description("期现套利")]
    SpotPerpCarry = 1
}

/// <summary>
/// 对冲组状态机。取值会持久化，新增只追加。
/// <c>OpeningFirstLeg → OpeningSecondLeg → Open → Closing → Closed</c> 是正常路径；
/// 第二腿失败进入 <c>RollingBack</c>，回滚成功为 <c>Failed</c>，回滚失败为 <c>Orphaned</c>（只剩一条腿，需人工处理）。
/// </summary>
public enum HedgeState
{
    [Description("开第一腿")]
    OpeningFirstLeg = 0,

    [Description("开第二腿")]
    OpeningSecondLeg = 1,

    [Description("持有中")]
    Open = 2,

    [Description("平仓中")]
    Closing = 3,

    [Description("已平仓")]
    Closed = 4,

    [Description("回滚中")]
    RollingBack = 5,

    [Description("开仓失败")]
    Failed = 6,

    [Description("孤腿待处理")]
    Orphaned = 7
}

/// <summary>对冲腿状态。取值会持久化，新增只追加。</summary>
public enum HedgeLegStatus
{
    [Description("待开仓")]
    Pending = 0,

    [Description("持有中")]
    Open = 1,

    [Description("已平仓")]
    Closed = 2,

    [Description("开仓失败")]
    Failed = 3
}

/// <summary>
/// 对冲组的一条腿。腿自带交易环境：同一组的两条腿可以落在不同场所（币安 × OKX），也可以是币安现货 + 任一永续。
/// </summary>
public sealed class HedgeLeg
{
    public required string GroupId { get; init; }

    /// <summary>腿序号：0 为先开的一腿，1 为后开的一腿。</summary>
    public required int Index { get; init; }

    public required TradingEnvironment Environment { get; init; }

    /// <summary>应用内部交易对（如 BTCUSDT），场所各自的合约名由客户端换算。</summary>
    public required string Symbol { get; init; }

    public required OrderSide OpenSide { get; init; }

    /// <summary>预检对齐后的目标数量（基础币），两条腿相同。</summary>
    public decimal TargetQuantity { get; set; }

    public decimal FilledQuantity { get; set; }

    public decimal AveragePrice { get; set; }

    public decimal? ClosePrice { get; set; }

    /// <summary>开平仓累计手续费（USDT，正数为支出）。</summary>
    public decimal Fee { get; set; }

    /// <summary>平仓已实现盈亏（USDT，不含手续费与资金费）。</summary>
    public decimal RealizedPnl { get; set; }

    /// <summary>累计已结算的资金费净额（USDT，收取为正、支付为负）。</summary>
    public decimal FundingCollectedUsd { get; set; }

    /// <summary>资金费已计入到哪个结算时间；下一轮只拉取这之后的流水。</summary>
    public DateTimeOffset? FundingSettledThrough { get; set; }

    public HedgeLegStatus Status { get; set; }

    public OrderSide CloseSide => OpenSide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;

    /// <summary>当前持有的名义本金（成交量 × 成交均价）。</summary>
    public decimal Notional => FilledQuantity * AveragePrice;
}

/// <summary>
/// 对冲组：一次由用户确认的双腿对冲，生命周期由 <c>HedgeGroupService</c> 管理。
/// </summary>
public sealed class HedgeGroup
{
    public required string Id { get; init; }

    public required HedgeKind Kind { get; init; }

    /// <summary>基础币（如 BTC）。</summary>
    public required string BaseAsset { get; init; }

    /// <summary>每条腿的目标名义本金（USDT）。</summary>
    public required decimal NotionalUsd { get; init; }

    /// <summary>对应的雷达机会键，用于复盘时与雷达预期并排对照；手动创建的组为空。</summary>
    public string? RadarRecordKey { get; init; }

    /// <summary>雷达行展示的净年化（%），确认时的预期值。</summary>
    public decimal? RadarNetAnnualizedPercent { get; init; }

    public HedgeState State { get; set; }

    /// <summary>仍有真实持仓的状态：持有中与孤腿（只剩一条腿）。监控、记账、对账与平仓只处理这两种。</summary>
    public static IReadOnlyList<HedgeState> HeldStates { get; } = [HedgeState.Open, HedgeState.Orphaned];

    /// <summary>未终结的状态：在持有之外还含开仓中、回滚中与平仓中——腿在交易所里或正在下单。对冲名义累计与「腿独占」都按它判断。</summary>
    public static IReadOnlyList<HedgeState> ActiveStates { get; } =
    [
        HedgeState.OpeningFirstLeg, HedgeState.OpeningSecondLeg, HedgeState.Open,
        HedgeState.Closing, HedgeState.RollingBack, HedgeState.Orphaned
    ];

    public bool IsHeld => HeldStates.Contains(State);

    /// <summary>最近一次失败、回滚或孤腿的原因，供界面与告警展示。</summary>
    public string? StateNote { get; set; }

    public required DateTimeOffset OpenedAt { get; init; }

    public DateTimeOffset? ClosedAt { get; set; }

    public string? ExitReason { get; set; }

    /// <summary>平仓结算的净盈亏（USDT）= 两腿已实现盈亏 − 手续费 + 资金费净额；未平仓为 null。</summary>
    public decimal? NetPnlUsd { get; set; }

    /// <summary>平仓结算的净年化（%）：净盈亏 ÷ 单腿名义本金，按持有天数年化；未平仓为 null。</summary>
    public decimal? NetAnnualizedPercent { get; set; }

    public List<HedgeLeg> Legs { get; init; } = [];
}

/// <summary>
/// 一次对冲的开仓计划。恒为「一多一空」：期现套利的多头腿是现货，跨所资金费差的多头腿是资金费较低的永续。
/// </summary>
public sealed record HedgePlan(
    HedgeKind Kind,
    string BaseAsset,
    HedgeLegPlan LongLeg,
    HedgeLegPlan ShortLeg,
    decimal NotionalUsd,
    string? RadarRecordKey,
    decimal? RadarNetAnnualizedPercent);

/// <summary>计划中的一条腿：落在哪个环境、交易哪个内部交易对。</summary>
public sealed record HedgeLegPlan(TradingEnvironment Environment, string Symbol);

/// <summary>
/// 对冲腿订单的标识：订单落进现有的 <c>trade_records.strategy_id</c>，不新增外键列，
/// 按组查询、风控放行与孤腿对账都认这个前缀。
/// </summary>
public static class HedgeOrderTag
{
    public const string Prefix = "hedge:";

    public static string For(string groupId) => Prefix + groupId;

    public static bool IsHedge(string strategyId) => strategyId.StartsWith(Prefix, StringComparison.Ordinal);
}
