using MarketAssistant.Prediction;

namespace MarketAssistant.Applications.Analysis;

/// <summary>
/// 预测市场结算风险预检：用可核对的市场字段给出结构化风险标签，不调用模型。
/// 规则歧义、结算来源缺失、临期、价差与流动性是预测市场最主要的亏损来源，先于 AI 结论提示。
/// </summary>
public static class PredictionRiskAssessor
{
    /// <summary>规则描述低于该长度视为"说不清结算口径"。</summary>
    private const int MinDescriptionLength = 80;

    /// <summary>距截止不足该时长视为临期（结算口径与流动性都会急剧变化）。</summary>
    private static readonly TimeSpan NearDeadlineWindow = TimeSpan.FromHours(24);

    /// <summary>盘口价差超过该概率值（5 个百分点）视为成本过高。</summary>
    private const decimal WideSpreadThreshold = 0.05m;

    /// <summary>市场流动性低于该美元金额视为难以承接结论对应的规模。</summary>
    private const decimal ThinLiquidityThreshold = 10_000m;

    public static IReadOnlyList<PredictionRiskItem> Assess(
        PredictionEvent predictionEvent,
        PredictionMarket market,
        PredictionResolution? resolution)
    {
        var items = new List<PredictionRiskItem>();

        var resolutionSource = market.ResolutionSource ?? predictionEvent.ResolutionSource;
        if (string.IsNullOrWhiteSpace(resolutionSource))
        {
            items.Add(new PredictionRiskItem(
                PredictionRiskLevel.Warning,
                "缺少结算来源",
                "事件与市场都没有给出结算来源，无法核对结果由谁裁定。"));
        }

        var description = market.Description ?? predictionEvent.Description;
        if (string.IsNullOrWhiteSpace(description))
        {
            items.Add(new PredictionRiskItem(
                PredictionRiskLevel.Warning,
                "缺少结算规则",
                "没有规则文本，无法判断什么条件下该 outcome 算赢。"));
        }
        else if (description.Length < MinDescriptionLength)
        {
            items.Add(new PredictionRiskItem(
                PredictionRiskLevel.Warning,
                "规则描述过短",
                $"规则文本只有 {description.Length} 个字符，结算口径可能存在未说明的边界。"));
        }

        var endDate = market.EndDate ?? predictionEvent.EndDate;
        if (endDate is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining < TimeSpan.Zero)
            {
                items.Add(new PredictionRiskItem(
                    PredictionRiskLevel.Danger,
                    "已过截止时间",
                    $"截止时间 {deadline.ToLocalTime():yyyy-MM-dd HH:mm} 已过，市场可能正在结算或已停止报价。"));
            }
            else if (remaining < NearDeadlineWindow)
            {
                items.Add(new PredictionRiskItem(
                    PredictionRiskLevel.Warning,
                    "临近截止",
                    $"距截止不足 {NearDeadlineWindow.TotalHours:F0} 小时，概率波动与结算口径都可能在短期内变化。"));
            }
        }

        if (market.Spread is { } spread && spread > WideSpreadThreshold)
        {
            items.Add(new PredictionRiskItem(
                PredictionRiskLevel.Warning,
                "价差过宽",
                $"盘口价差 {spread * 100:0.##} 个百分点，超过 {WideSpreadThreshold * 100:0.##}，边际可能被交易成本吃掉。"));
        }

        if (market.Liquidity is { } liquidity && liquidity < ThinLiquidityThreshold)
        {
            items.Add(new PredictionRiskItem(
                PredictionRiskLevel.Warning,
                "流动性不足",
                $"市场流动性 ${liquidity:N2}，低于 ${ThinLiquidityThreshold:N0}，价格容易因小额成交失真。"));
        }

        if (resolution is { } state)
        {
            if (state.WasDisputed || state.Status.Equals("disputed", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new PredictionRiskItem(
                    PredictionRiskLevel.Danger,
                    "结算存在争议",
                    "该市场结算结果曾被提出争议，结果可能被推翻或延迟。"));
            }
            else if (state.Status.Equals("PAUSED", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new PredictionRiskItem(
                    PredictionRiskLevel.Warning,
                    "市场已暂停",
                    "市场处于暂停状态，报价与结算都可能延后。"));
            }
        }

        return items;
    }
}
