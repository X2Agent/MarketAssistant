using System.Text;
using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Extensions;
using Microsoft.Extensions.AI;

namespace MarketAssistant.Services.Export;

/// <summary>
/// 将市场分析报告导出为 Markdown 格式
/// </summary>
public static class MarkdownReportExporter
{
    /// <summary>
    /// 将 MarketAnalysisReport 转换为 Markdown 文本
    /// </summary>
    public static string Export(MarketAnalysisReport report)
    {
        var cr = report.CoordinatorResult;
        var sb = new StringBuilder();

        sb.AppendLine($"# {EscapeInline(report.AssetSymbol)} 投资分析报告");
        sb.AppendLine();
        sb.AppendLine($"> 生成时间：{report.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        sb.AppendLine("> 评级、评分、目标价与操作建议均为 AI 推断；关键指标为模型从工具结果提取的摘录，未经独立核验。");
        sb.AppendLine();

        AppendReliabilitySection(sb, report);
        AppendRunEvidenceSection(sb, report.RunEvidence);

        sb.AppendLine("## 综合评级（AI 推断）");
        sb.AppendLine();
        sb.AppendLine($"| 指标 | 值 |");
        sb.AppendLine($"|------|------|");
        sb.AppendLine($"| 综合评分 | **{cr.OverallScore:F1}** / 10 |");
        sb.AppendLine($"| 投资评级 | {EscapeTableCell(cr.InvestmentRating.GetDescription())} |");
        sb.AppendLine($"| 目标价格 | {EscapeTableCell(cr.TargetPrice)} |");
        sb.AppendLine($"| 价格预期 | {EscapeTableCell(cr.PriceChangeExpectation)} |");
        sb.AppendLine($"| 投资周期 | {EscapeTableCell(cr.DescribeTimeHorizon())} |");
        sb.AppendLine($"| 风险等级 | {EscapeTableCell(cr.RiskLevel.GetDescription())} |");
        sb.AppendLine($"| 置信度 | {cr.ConfidencePercentage:F0}% |");
        sb.AppendLine();

        sb.AppendLine("## 各维度评分（AI 推断）");
        sb.AppendLine();
        var ds = cr.DimensionScores;
        sb.AppendLine($"| 维度 | 评分 |");
        sb.AppendLine($"|------|------|");
        sb.AppendLine($"| 基本面 | {ds.Fundamental:F1} |");
        sb.AppendLine($"| 技术面 | {ds.Technical:F1} |");
        sb.AppendLine($"| 财务面 | {ds.Financial:F1} |");
        sb.AppendLine($"| 市场情绪 | {ds.Sentiment:F1} |");
        sb.AppendLine($"| 新闻事件 | {ds.News:F1} |");
        if (ds.CryptoMetrics.HasValue)
        {
            sb.AppendLine($"| 虚拟币指标 | {ds.CryptoMetrics.Value:F1} |");
        }
        sb.AppendLine();

        AppendListSection(sb, "操作建议", cr.OperationSuggestions);
        AppendListSection(sb, "投资亮点", cr.InvestmentHighlights);
        AppendListSection(sb, "风险因素", cr.RiskFactors);

        if (!string.IsNullOrWhiteSpace(cr.ConsensusAnalysis))
        {
            sb.AppendLine("## 核心共识");
            sb.AppendLine();
            sb.AppendLine(EscapeInline(cr.ConsensusAnalysis));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(cr.DisagreementAnalysis))
        {
            sb.AppendLine("## 主要分歧");
            sb.AppendLine();
            sb.AppendLine(EscapeInline(cr.DisagreementAnalysis));
            sb.AppendLine();
        }

        if (cr.KeyIndicators is { Count: > 0 })
        {
            sb.AppendLine("## 关键指标（AI 从工具结果摘录，未独立核验）");
            sb.AppendLine();
            sb.AppendLine("| 来源 | 类别 | 指标 | 值 | 信号 | 建议 |");
            sb.AppendLine("|------|------|------|------|------|------|");
            foreach (var ki in cr.KeyIndicators)
            {
                sb.AppendLine($"| {EscapeTableCell(ki.AnalystSource)} | {EscapeTableCell(ki.Category)} | {EscapeTableCell(ki.Name)} | {EscapeTableCell(ki.Value)} | {EscapeTableCell(ki.Signal)} | {EscapeTableCell(ki.Suggestion)} |");
            }
            sb.AppendLine();
        }

        AppendAnalystMessagesSection(sb, report.AnalystMessages);

        if (!string.IsNullOrWhiteSpace(cr.Summary))
        {
            sb.AppendLine("## 一句话总结");
            sb.AppendLine();
            sb.AppendLine($"**{EscapeInline(cr.Summary)}**");
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("*本报告由 MarketAssistant AI 多 Agent 系统自动生成，仅供参考，不构成投资建议。*");

        return sb.ToString();
    }

    private static void AppendListSection(StringBuilder sb, string title, List<string>? items)
    {
        if (items is not { Count: > 0 }) return;

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        foreach (var item in items)
        {
            sb.AppendLine($"- {EscapeInline(item)}");
        }
        sb.AppendLine();
    }

    private static void AppendReliabilitySection(StringBuilder sb, MarketAnalysisReport report)
    {
        var qm = report.CoordinatorResult.QualityMetrics;
        var failures = report.RunEvidence?.FailedAnalysts is { Count: > 0 } recordedFailures
            ? recordedFailures
            : ReportReliabilityNotes.ExtractFailedAnalysts(report.AnalystMessages);
        var hasRunRecords = report.AnalystMessages.Count > 0;
        var hasAiAssessment = qm.DataCompletenessPercent > 0 || qm.AnalystConsensusPercent > 0
            || !string.IsNullOrWhiteSpace(qm.LimitationsNote)
            || qm.MissingDataDimensions is { Count: > 0 };

        sb.AppendLine("## 数据可信度与局限");
        sb.AppendLine();
        if (failures.Count > 0)
        {
            sb.AppendLine("**程序记录：以下分析师未完成，其结论缺失。**");
            sb.AppendLine();
            foreach (var failure in failures)
                sb.AppendLine($"- {EscapeInline(failure)}");
        }
        else if (hasRunRecords)
        {
            sb.AppendLine("程序未在本次分析师运行消息中发现失败标记；这不代表行情、财务或新闻数据完整。");
        }
        else
        {
            sb.AppendLine("历史报告未保留完整运行记录，无法确认是否有分析师失败。");
        }
        sb.AppendLine();

        if (hasAiAssessment)
        {
            sb.AppendLine("### AI 自评质量与缺口（未经程序独立核验）");
            sb.AppendLine();
            if (qm.DataCompletenessPercent > 0 || qm.AnalystConsensusPercent > 0)
            {
                sb.AppendLine($"- AI 自评数据完整度：{qm.DataCompletenessPercent}%");
                sb.AppendLine($"- AI 自评分析师一致性：{qm.AnalystConsensusPercent}%");
                sb.AppendLine($"- AI 自评质量等级：{EscapeInline(GetQualityLevelText(qm.OverallQualityLevel))}");
            }

            if (qm.MissingDataDimensions is { Count: > 0 })
            {
                sb.AppendLine();
                sb.AppendLine("**以下数据维度由 AI 自评缺失：**");
                sb.AppendLine();
                foreach (var dim in qm.MissingDataDimensions)
                    sb.AppendLine($"- {EscapeInline(dim)}");
            }

            if (!string.IsNullOrWhiteSpace(qm.LimitationsNote))
            {
                sb.AppendLine();
                sb.AppendLine("**AI 自评局限：**");
                sb.AppendLine();
                sb.AppendLine(EscapeInline(qm.LimitationsNote));
            }
            sb.AppendLine();
        }
    }

    private static void AppendRunEvidenceSection(StringBuilder sb, AnalysisRunEvidence? evidence)
    {
        if (evidence is null)
            return;

        sb.AppendLine("## 运行记录");
        sb.AppendLine();
        sb.AppendLine($"- 分析开始：{evidence.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 耗时：{evidence.Elapsed.TotalSeconds:F1} 秒");
        if (evidence.Models.Count > 0)
        {
            sb.AppendLine("- 实际模型：");
            foreach (var model in evidence.Models)
                sb.AppendLine($"  - {EscapeInline(model.Role)}：{EscapeInline(model.ProviderId)} / {EscapeInline(model.ModelId)}");
        }
        if (evidence.Tools is { Count: > 0 })
        {
            sb.AppendLine("- 工具调用：");
            foreach (var tool in evidence.Tools)
                sb.AppendLine($"  - {EscapeInline(tool.Source ?? "来源未记录")} · {EscapeInline(tool.Tool)} · 最近调用结束 {tool.LastCompletedAtUtc.ToLocalTime():HH:mm:ss} · 完成 {tool.CompletedCount} / 失败 {tool.FailedCount}");
        }
        sb.AppendLine("- 工具调用结束时间不是行情发布时间，不能证明数据新鲜度；未记录的来源保持未知。");
        sb.AppendLine();
    }

    private static void AppendAnalystMessagesSection(StringBuilder sb, List<ChatMessage>? messages)
    {
        if (messages is not { Count: > 0 }) return;

        sb.AppendLine("## 各分析师详细分析");
        sb.AppendLine();
        foreach (var message in messages)
        {
            var author = string.IsNullOrWhiteSpace(message.AuthorName)
                ? GetRoleDisplayName(message.Role)
                : AnalystDisplayNameMapper.GetDisplayName(message.AuthorName);
            if (string.IsNullOrWhiteSpace(message.Text)) continue;

            sb.AppendLine($"### {EscapeInline(author)}");
            sb.AppendLine();
            AppendAnalystText(sb, message.Text);
            sb.AppendLine();
        }
    }

    /// <summary>
    /// 分析师产物是结构化 JSON：以 json 代码块原样输出，避免行内转义破坏引号、反斜杠与围栏。
    /// 与聊天卡片、信号解析同一语义——只认文本里的首个结果 JSON，前后的说明文字、代码围栏、
    /// 模型重复输出的第二份都不进导出。不含 JSON 的文本（如失败标记）整体按行内转义。
    /// </summary>
    private static void AppendAnalystText(StringBuilder sb, string text)
    {
        if (!LlmJsonExtractor.TryExtractJson(text, out var json))
        {
            sb.AppendLine(EscapeInline(text));
            return;
        }

        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
    }

    private static string GetQualityLevelText(AnalysisQualityLevel level) => level switch
    {
        AnalysisQualityLevel.High => "高（数据充分、分析师一致性高、置信度强）",
        AnalysisQualityLevel.Medium => "中（部分数据缺失或分析师存在一定分歧）",
        AnalysisQualityLevel.Low => "低（大量数据缺失或分析师严重分歧，结论仅供参考）",
        _ => "未知"
    };

    private static string GetRoleDisplayName(ChatRole role)
    {
        if (role == ChatRole.Assistant) return "分析师";
        if (role == ChatRole.User) return "用户";
        if (role == ChatRole.System) return "系统";
        if (role == ChatRole.Tool) return "工具";
        return role.Value ?? "未知";
    }

    /// <summary>
    /// 转义 Markdown 表格单元格中的特殊字符：管道符（会破坏表格结构）、反斜杠（转义符）、换行符。
    /// </summary>
    private static string EscapeTableCell(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("\\", "\\\\")
            .Replace("|", "\\|")
            .Replace("\r\n", " ")
            .Replace("\r", " ")
            .Replace("\n", " ");
    }

    /// <summary>
    /// 转义行内 Markdown 文本中的特殊字符：反斜杠、星号、下划线、反引号、管道符。
    /// 不转义换行符，以保留段落结构。
    /// </summary>
    private static string EscapeInline(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("\\", "\\\\")
            .Replace("*", "\\*")
            .Replace("_", "\\_")
            .Replace("`", "\\`")
            .Replace("|", "\\|");
    }
}
