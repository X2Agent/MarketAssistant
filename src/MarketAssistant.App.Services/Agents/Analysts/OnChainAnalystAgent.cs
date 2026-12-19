using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.Analysts.Attributes;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.PromptConfiguration;
using MarketAssistant.Agents.Tools.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.ComponentModel;

namespace MarketAssistant.Services.Agents.Analysts;

/// <summary>
/// 链上分析师代理（仅虚拟币市场）
/// 聚焦代币合约安全、持仓与流动性结构、DeFi 协议基本面、公链生态与稳定币，只给证据与风险，不产出方向性评级。
/// 标为必需分析师：链上审计原先由基本面分析师提供，升级后老用户的设置里没有该角色的开关记录，必需标记保证链上分析不会因此消失。
/// </summary>
[DisplayName("链上分析师")]
[Description("专注于加密资产的链上基本面与合约安全：协议 TVL 与收入、公链生态、稳定币、持仓集中度与撤池风险")]
[RequiredAnalyst]
[RequiresTools(typeof(IOnChainTools))]
[SupportedMarkets(MarketType.Crypto)]
public class OnChainAnalystAgent(
    IChatClient chatClient,
    IList<AITool> tools,
    AnalystPromptConfig config,
    StructuredOutputMode structuredOutputMode,
    AIContextProvider[]? aiContextProviders = null) : AnalystAgentBase(
        chatClient,
        config,
        typeof(OnChainAnalysisResult),
        structuredOutputMode,
        tools,
        aiContextProviders)
{
}
