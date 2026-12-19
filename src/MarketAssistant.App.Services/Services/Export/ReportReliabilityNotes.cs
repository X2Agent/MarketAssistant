using MarketAssistant.Agents.Analysts;
using Microsoft.Extensions.AI;

namespace MarketAssistant.Services.Export;

/// <summary>
/// 从工作流保留的消息中提取程序记录的分析师失败项，供报告界面与导出共用。
/// </summary>
public static class ReportReliabilityNotes
{
    public static IReadOnlyList<string> ExtractFailedAnalysts(IEnumerable<ChatMessage>? messages)
    {
        if (messages is null)
            return [];

        var failures = new List<string>();
        foreach (var message in messages)
        {
            if (!AnalystFailureMessages.IsFailureMarker(message.Text))
                continue;

            var agentName = AnalystFailureMessages.ExtractAgentName(message.Text);
            var displayName = string.IsNullOrWhiteSpace(agentName)
                ? "未知分析师"
                : AnalystDisplayNameMapper.GetDisplayName(agentName);
            var reason = AnalystFailureMessages.ExtractFailureReason(message.Text);
            failures.Add($"{displayName}：{reason}");
        }

        return failures;
    }
}
