using MarketAssistant.Applications.Assets;
using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.PriceAlert;

/// <summary>
/// <see cref="PriceAlertService"/> 的告警文案部分：标题与正文都是纯函数，不读写服务状态。
/// </summary>
public sealed partial class PriceAlertService
{
    private static string BuildAlertTitle(PriceAlertRule rule)
    {
        var conditionText = ConditionText(rule.Condition);
        var assetText = $"{rule.AssetName}({rule.DisplayAssetCode})";
        // 指标类条件中，交叉（金叉/死叉）与突破（布林上下轨）没有数值目标，标题只保留条件语义
        if (rule.IsIndicatorCondition && !HasNumericTarget(rule.Condition))
            return $"{assetText} {conditionText}";

        var targetText = rule.IsPercentCondition ? $"{rule.TargetPrice:N2}%" : FormatPrice(rule, rule.TargetPrice);
        return $"{assetText} {conditionText} {targetText}";
    }

    /// <summary>价格展示：链上代币价格跨度极大（0.000003 级），按量级取位；其余沿用两位小数。</summary>
    private static string FormatPrice(PriceAlertRule rule, decimal price) =>
        CryptoAssetRef.IsChainToken(rule.AssetCode)
            ? PriceFormatter.Format(price, rule.MarketType)
            : price.ToString("N2");

    /// <summary>指标条件是否携带数值目标（量比倍数 / RSI 阈值）。</summary>
    private static bool HasNumericTarget(AlertCondition condition) => condition is
        AlertCondition.VolumeRatioAbove or AlertCondition.RsiAbove or AlertCondition.RsiBelow;

    private static string ConditionText(AlertCondition condition) => condition switch
    {
        AlertCondition.PriceAbove => "涨破",
        AlertCondition.PriceBelow => "跌破",
        AlertCondition.ChangePercentAbove => "涨幅超过",
        AlertCondition.ChangePercentBelow => "跌幅超过",
        AlertCondition.VolumeRatioAbove => "量比超过",
        AlertCondition.MacdGoldenCross => "MACD金叉",
        AlertCondition.MacdDeadCross => "MACD死叉",
        AlertCondition.RsiAbove => "RSI超过",
        AlertCondition.RsiBelow => "RSI低于",
        AlertCondition.KdjGoldenCross => "KDJ金叉",
        AlertCondition.KdjDeadCross => "KDJ死叉",
        AlertCondition.BollUpperBreak => "突破布林上轨",
        AlertCondition.BollLowerBreak => "跌破布林下轨",
        AlertCondition.MaGoldenCross => "MA金叉",
        AlertCondition.MaDeadCross => "MA死叉",
        _ => "达到"
    };

    private static string BuildAlertContent(PriceAlertRule rule, decimal lastPrice, decimal? changePercent)
    {
        var valueText = rule.IsPercentCondition && changePercent.HasValue
            ? $"{changePercent.Value:N2}%"
            : FormatPrice(rule, lastPrice);
        return $"当前 {valueText}，已进入告警区间";
    }

    /// <summary>指标类告警内容：给出触发时的实际指标读数与所用 K 线周期。</summary>
    private static string BuildIndicatorAlertContent(PriceAlertRule rule, AlertRuleMetric metric)
    {
        var period = rule.KLinePeriodText;
        return rule.Condition switch
        {
            AlertCondition.VolumeRatioAbove =>
                $"当前量比 {metric.VolumeRatio:N2}，已超过 {rule.TargetPrice:N2}（{period}）",
            AlertCondition.RsiAbove =>
                $"当前 RSI {metric.Rsi:N1}，已超过 {rule.TargetPrice:N0}（{period}）",
            AlertCondition.RsiBelow =>
                $"当前 RSI {metric.Rsi:N1}，已低于 {rule.TargetPrice:N0}（{period}）",
            AlertCondition.MacdGoldenCross or AlertCondition.MacdDeadCross =>
                $"MACD DIFF {metric.MacdDiff:N4} / DEA {metric.MacdDea:N4}（{period}）",
            AlertCondition.KdjGoldenCross or AlertCondition.KdjDeadCross =>
                $"KDJ K {metric.KdjK:N2} / D {metric.KdjD:N2}（{period}）",
            AlertCondition.MaGoldenCross or AlertCondition.MaDeadCross =>
                $"MA5 {metric.MaShort:N2} / MA10 {metric.MaLong:N2}（{period}）",
            AlertCondition.BollUpperBreak =>
                $"收盘 {metric.ClosePrice:N2} 突破布林上轨 {metric.BollUpper:N2}（{period}）",
            AlertCondition.BollLowerBreak =>
                $"收盘 {metric.ClosePrice:N2} 跌破布林下轨 {metric.BollLower:N2}（{period}）",
            _ => $"指标条件已满足（{period}）"
        };
    }
}
