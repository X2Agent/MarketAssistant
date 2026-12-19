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
/// 预测市场分析师代理
/// 基于 Polymarket 事件规则、盘口与概率历史评估结果定价是否存在边际
/// </summary>
[DisplayName("预测市场分析师")]
[Description("基于事件规则、盘口、概率历史与可验证公开信息评估预测市场定价边际")]
[SupportedMarkets(MarketType.Prediction)]
[RequiresTools(typeof(IPredictionDataTools))]
[RequiredAnalyst]
public class PredictionAnalystAgent(
    IChatClient chatClient,
    IList<AITool> tools,
    GroundingSearchTools searchTools,
    AnalystPromptConfig config,
    StructuredOutputMode structuredOutputMode,
    AIContextProvider[]? aiContextProviders = null) : AnalystAgentBase(
        chatClient,
        config,
        typeof(PredictionAnalysisResult),
        structuredOutputMode,
        [.. tools, AIFunctionFactory.Create(searchTools.SearchAsync)],
        aiContextProviders)
{
}
