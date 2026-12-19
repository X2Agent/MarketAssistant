using System.ComponentModel;

namespace MarketAssistant.Applications.Analysis;

/// <summary>结算风险等级：需要留意 / 明确风险。低优先的「提示」由页面其他位置（状态标签、元信息）表达，不在这里重复。</summary>
public enum PredictionRiskLevel
{
    [Description("需要留意")]
    Warning,

    [Description("明确风险")]
    Danger
}

/// <summary>单条结算风险：等级、标题与具体依据。</summary>
public sealed record PredictionRiskItem(PredictionRiskLevel Level, string Title, string Detail);
