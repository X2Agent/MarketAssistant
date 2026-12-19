using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace MarketAssistant.Agents.MarketAnalysis.Models;

[Description("预测市场分析师的结构化决策结果：比较市场隐含概率与合理概率，给出方向性判断、置信度与证据缺口")]
public sealed class PredictionAnalysisResult
{
    [MinLength(2)]
    [MaxLength(200)]
    [Description("分析对象摘要：事件标题 / 市场问题 / outcome 名称，按给定上下文原样整理，不得编造")]
    public string Subject { get; set; } = string.Empty;

    [Range(0, 1)]
    [Description("该 outcome 的市场隐含概率（0–1，来自当前价格或盘口；无报价时为 null）")]
    public decimal? MarketImpliedProbability { get; set; }

    [Range(0, 1)]
    [Description("AI 估计的合理概率（0–1），必须基于规则、数据与可验证证据")]
    public decimal EstimatedFairProbability { get; set; }

    [Range(-1, 1)]
    [Description("边际 = 合理概率 - 市场隐含概率（正数表示市场低估该 outcome，负数表示高估；无报价时为 null）")]
    public decimal? Edge { get; set; }

    [Description("结论：Undervalued 市场低估该 outcome / Overvalued 市场高估该 outcome / Fair 定价合理 / InsufficientData 数据不足无法判断")]
    public PredictionVerdict Verdict { get; set; }

    [Range(0, 100)]
    [Description("置信度百分比 0–100，反映证据完整度与结论可靠度")]
    public float ConfidencePercentage { get; set; }

    [MinLength(10)]
    [MaxLength(200)]
    [Description("研究性决策建议及其含义；不得包含下单指令或承诺收益")]
    public string Recommendation { get; set; } = string.Empty;

    [MinLength(1)]
    [MaxLength(5)]
    [Description("支持结论的关键驱动因素（引用规则、盘口、概率历史或搜索证据）")]
    public List<string> KeyDrivers { get; set; } = [];

    [MinLength(1)]
    [MaxLength(5)]
    [Description("主要风险与反方证据")]
    public List<string> Risks { get; set; } = [];

    [MaxLength(5)]
    [Description("缺失或无法验证的数据、规则或结算信息；无缺口时为空列表")]
    public List<string> DataGaps { get; set; } = [];

    [MinLength(5)]
    [MaxLength(200)]
    [Description("对结算规则、结算来源与截止时间清晰度的评估")]
    public string ResolutionAssessment { get; set; } = string.Empty;

    [MinLength(5)]
    [MaxLength(200)]
    [Description("对盘口价差、深度与流动性能否支持该结论的评估")]
    public string LiquidityAssessment { get; set; } = string.Empty;

    [MinLength(20)]
    [MaxLength(600)]
    [Description("推理摘要：如何从工具数据与证据得到合理概率与最终结论")]
    public string ReasoningSummary { get; set; } = string.Empty;
}

[Description("预测市场定价结论")]
public enum PredictionVerdict
{
    [Description("市场低估该 outcome")]
    Undervalued,

    [Description("市场高估该 outcome")]
    Overvalued,

    [Description("定价合理，无明显边际")]
    Fair,

    [Description("数据不足，无法判断")]
    InsufficientData
}
