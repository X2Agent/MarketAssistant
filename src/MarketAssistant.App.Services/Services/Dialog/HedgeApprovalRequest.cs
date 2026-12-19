using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Dialog;

/// <summary>对冲批准框里的一条腿：落在哪个环境、做什么、多大、需要多少资金。</summary>
/// <param name="EnvironmentText">交易环境名称（如“Binance 实盘合约”）</param>
/// <param name="IsTestnet">测试网 / Demo 环境（虚拟资金）</param>
/// <param name="ActionText">开多 / 开空 / 买入现货</param>
/// <param name="IsBuy">买入方向（用于配色）</param>
/// <param name="RequirementText">占用保证金与强平距离（合约腿），或买入所需资金（现货腿）</param>
public sealed record HedgeApprovalLeg(
    string EnvironmentText,
    bool IsTestnet,
    string Symbol,
    string ActionText,
    bool IsBuy,
    decimal Quantity,
    decimal Price,
    decimal NotionalUsd,
    string RequirementText);

/// <summary>
/// 对冲开仓人审确认的展示数据。腿按实际开仓顺序排列。
/// 超时本身由调用方的取消令牌驱动，<see cref="Deadline"/> 只用于窗口内的倒计时展示。
/// </summary>
public sealed record HedgeApprovalRequest(
    string Summary,
    IReadOnlyList<HedgeApprovalLeg> Legs,
    string RadarText,
    string RevaluedText,
    string WorstCaseText,
    IReadOnlyList<string> Warnings,
    DateTimeOffset Deadline)
{
    /// <summary>两条腿都在测试环境；只要有一条在实盘就按实盘展示（预检保证两条腿同为实盘或同为测试环境）。</summary>
    public bool IsTestnet => Legs.All(leg => leg.IsTestnet);

    public string EnvironmentText => IsTestnet ? "测试环境（虚拟资金）" : "实盘（真实资金）";

    public bool HasWarnings => Warnings.Count > 0;

    public static HedgeApprovalRequest From(HedgeConfirmationRequest confirmation, DateTimeOffset deadline) => new(
        $"{confirmation.Kind.GetDescription()} {confirmation.BaseAsset}（每条腿名义约 {confirmation.NotionalUsd:N0} USDT）",
        [.. confirmation.Legs.Select(ToLeg)],
        confirmation.RadarNetAnnualizedPercent is { } radar
            ? $"雷达扫描时：扣费后年化 {radar:+0.0;-0.0;0.0}%"
            : "这个组合不是从雷达机会创建的，没有雷达预期",
        BuildRevaluedText(confirmation),
        $"第二腿失败时，会立即以市价平掉第一腿，估计损失约 {confirmation.WorstCaseLossUsd:N2} USDT（手续费 + 滑点；极端行情下可能更大）",
        confirmation.Warnings,
        deadline);

    /// <summary>
    /// 实时重估一行：不利的入场价差已计入扣费后年化，有利的不计入收益，两者都把数字写明，让用户知道开仓时就站在什么价差上。
    /// </summary>
    private static string BuildRevaluedText(HedgeConfirmationRequest confirmation)
    {
        var text = $"实时重估：扣费后年化 {confirmation.RevaluedNetAnnualizedPercent:+0.0;-0.0;0.0}%（用刚取的行情重算，已扣手续费与滑点估算";
        if (confirmation.EntrySpreadBps is < 0)
            text += $"与不利的入场价差 {confirmation.EntrySpreadBps:0.#} bps";

        text += "，不含资金费翻转与基差漂移）";
        if (confirmation.EntrySpreadBps is >= 0)
            text += $"。入场价差 {confirmation.EntrySpreadBps:+0.#;-0.#;0} bps（做空侧标记价不低于做多侧，对你有利；价差不保证收敛，未计入收益）";

        return text;
    }

    private static HedgeApprovalLeg ToLeg(HedgeConfirmationLeg leg)
    {
        var isBuy = leg.Side == OrderSide.Buy;
        var action = leg.Environment.IsFutures
            ? isBuy ? "开多" : "开空"
            : isBuy ? "买入现货" : "卖出现货";
        var requirement = leg.LiquidationDistancePercent is { } distance
            ? $"占用保证金约 {leg.RequiredMarginUsd:N2} USDT，强平距离粗估约 {distance:0.#}%（已含维持保证金率）"
            : $"需要约 {leg.RequiredMarginUsd:N2} USDT 的现货资金";
        return new HedgeApprovalLeg(
            TradingEnvironmentService.GetDisplayName(leg.Environment),
            leg.Environment.IsTestnet,
            leg.Symbol,
            action,
            isBuy,
            leg.Quantity,
            leg.ReferencePrice,
            leg.NotionalUsd,
            requirement);
    }
}
