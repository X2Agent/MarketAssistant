using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.Analysts.Attributes;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.PromptConfiguration;
using MarketAssistant.Agents.Tools;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.ComponentModel;

namespace MarketAssistant.Services.Agents.Analysts;

/// <summary>
/// 预测市场事件级扫描代理
/// 一次运行评估同一事件下的全部候选市场，输出按边际可比较的逐市场结论
/// </summary>
[DisplayName("预测市场扫描分析师")]
[Description("对同一预测事件下的全部候选市场做批量定价扫描，输出逐市场边际与事件级自洽性结论")]
[SupportedMarkets(MarketType.Prediction)]
[RequiresTools(typeof(IPredictionDataTools))]
[RequiredAnalyst]
public class PredictionScanAnalystAgent(
    IChatClient chatClient,
    IList<AITool> tools,
    GroundingSearchTools searchTools,
    AnalystPromptConfig config,
    StructuredOutputMode structuredOutputMode,
    AIContextProvider[]? aiContextProviders = null) : AnalystAgentBase(
        chatClient,
        config,
        typeof(PredictionEventScanResult),
        structuredOutputMode,
        [.. tools, AIFunctionFactory.Create(searchTools.SearchAsync)],
        aiContextProviders)
{
}
