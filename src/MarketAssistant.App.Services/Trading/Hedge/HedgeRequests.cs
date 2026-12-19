using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>对冲确认框里的一条腿：落在哪个环境、买卖什么、多大、占多少保证金。</summary>
/// <param name="RequiredMarginUsd">占用保证金（合约腿）或买入资金（现货腿）</param>
/// <param name="LiquidationDistancePercent">强平距离粗估（%，永续腿）；现货腿为 null</param>
public sealed record HedgeConfirmationLeg(
    TradingEnvironment Environment,
    string Symbol,
    OrderSide Side,
    decimal Quantity,
    decimal ReferencePrice,
    decimal RequiredMarginUsd,
    decimal? LiquidationDistancePercent)
{
    public decimal NotionalUsd => Quantity * ReferencePrice;
}

/// <summary>
/// 开对冲组前给用户的确认内容。<see cref="Legs"/> 按实际开仓顺序排列。
/// 新旧净年化并排展示：雷达行上的数字是扫描时的快照，确认前已用实时行情重估。
/// </summary>
/// <param name="RadarNetAnnualizedPercent">雷达行展示的扣费后年化；手动创建的组为 null</param>
/// <param name="RevaluedNetAnnualizedPercent">用实时行情重估的扣费后年化</param>
/// <param name="WorstCaseLossUsd">第二腿失败、回滚第一腿的估计损失（手续费 + 滑点）</param>
/// <param name="Warnings">不拦截开仓、但用户必须看到的提示（如标的存在紧急告警）</param>
/// <param name="EntrySpreadBps">跨所组合重估时的入场价差（bps，做空侧标记价相对做多侧，正值有利）；不是跨所组合为 null</param>
public sealed record HedgeConfirmationRequest(
    HedgeKind Kind,
    string BaseAsset,
    IReadOnlyList<HedgeConfirmationLeg> Legs,
    decimal? RadarNetAnnualizedPercent,
    decimal RevaluedNetAnnualizedPercent,
    decimal WorstCaseLossUsd,
    IReadOnlyList<string> Warnings,
    decimal? EntrySpreadBps = null)
{
    /// <summary>每条腿的名义本金（两条腿数量相同，价格略有差异时取较大者展示）。</summary>
    public decimal NotionalUsd => Legs.Max(leg => leg.NotionalUsd);
}

/// <summary>
/// 开仓结果。预检拒绝与用户拒绝时 <see cref="Group"/> 为 null（没有任何订单发出、也没有落库）；
/// 其余失败（第一腿被拒、第二腿失败已回滚、孤腿）都带着已落库的组，供界面展示状态。
/// </summary>
/// <param name="UserDeclined">用户在确认框里拒绝（含超时、没有确认窗口）：是用户自己的选择，界面不必再弹框解释</param>
public sealed record HedgeOpenResult(bool Success, HedgeGroup? Group, string Message, bool UserDeclined = false)
{
    public static HedgeOpenResult Rejected(string message) => new(false, null, message);

    public static HedgeOpenResult Declined(string message) => new(false, null, message, UserDeclined: true);
}

/// <summary>平仓结果：<see cref="Group"/> 是平仓后的最新状态，部分腿平不掉时为 <see cref="HedgeState.Orphaned"/>。</summary>
public sealed record HedgeCloseResult(bool Success, HedgeGroup Group, string Message);
