using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace MarketAssistant.Agents.MarketAnalysis.Models;

[Description("预测市场事件级扫描结果：对同一事件下的每个候选市场给出隐含概率、合理概率、边际与结论")]
public sealed class PredictionEventScanResult
{
    [MinLength(2)]
    [MaxLength(200)]
    [Description("扫描对象摘要：事件标题与市场数量，按给定上下文原样整理，不得编造")]
    public string Subject { get; set; } = string.Empty;

    [MinLength(1)]
    [MaxLength(12)]
    [Description("逐市场评估结果；必须覆盖上下文中列出的每一个市场，一个都不能省略")]
    public List<PredictionMarketScanItem> Markets { get; set; } = [];

    [MinLength(10)]
    [MaxLength(400)]
    [Description("事件级结论：整体定价是否自洽、哪几个市场边际最大、共同的证据缺口")]
    public string Summary { get; set; } = string.Empty;
}

[Description("事件级扫描中的单个市场评估")]
public sealed class PredictionMarketScanItem
{
    [MinLength(1)]
    [MaxLength(120)]
    [Description("市场标识：必须原样回填上下文中给出的 conditionId，不得改写或编造")]
    public string MarketId { get; set; } = string.Empty;

    [MinLength(2)]
    [MaxLength(200)]
    [Description("市场问题：原样回填上下文中的问题文本")]
    public string Question { get; set; } = string.Empty;

    [Range(0, 1)]
    [Description("该市场目标 outcome 的市场隐含概率（0–1，来自当前价格或盘口；无报价时为 null）")]
    public decimal? MarketImpliedProbability { get; set; }

    [Range(0, 1)]
    [Description("AI 估计的合理概率（0–1），必须基于规则、数据与可验证证据")]
    public decimal EstimatedFairProbability { get; set; }

    [Range(-1, 1)]
    [Description("边际 = 合理概率 - 市场隐含概率；无报价时为 null")]
    public decimal? Edge { get; set; }

    [Description("结论：Undervalued 市场低估 / Overvalued 市场高估 / Fair 定价合理 / InsufficientData 数据不足")]
    public PredictionVerdict Verdict { get; set; }

    [Range(0, 100)]
    [Description("置信度百分比 0–100")]
    public float ConfidencePercentage { get; set; }

    [MinLength(5)]
    [MaxLength(160)]
    [Description("一句话依据：规则解读、盘口特征、概率历史或外部证据；数据不足时写明缺什么")]
    public string Note { get; set; } = string.Empty;
}
