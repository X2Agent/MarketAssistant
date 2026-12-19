using MarketAssistant.Agents.Middleware;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Trading;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Infrastructure.Factories;

/// <summary>
/// 交易 Agent 工厂接口
/// </summary>
public interface ITradingAgentFactory
{
    /// <summary>创建自动交易 Agent；账户与策略只读工具随所属交易环境创建，由调用方传入。</summary>
    AIAgent CreateAutomationAgent(ITradingExecutionTools executionTools, IStrategyTools strategyTools);
}

/// <summary>
/// 交易 Agent 工厂实现。<see cref="MarketAssistant.Services.Market.MarketContext.CurrentMarket"/> 仅影响界面与分析链路；
/// 自主交易的行情与技术指标工具<strong>始终</strong>使用 <see cref="MarketType.Crypto"/> 的 Keyed 注册，与当前所选市场无关；
/// 账户与策略工具随所属交易环境创建，由调用方传入。
/// </summary>
public class TradingAgentFactory(
    IServiceProvider serviceProvider,
    IChatClientFactory chatClientFactory,
    TokenTrackingMiddleware tokenTracking,
    ILogger<TradingAgentFactory> logger) : AgentFactoryBase(serviceProvider, tokenTracking, logger), ITradingAgentFactory
{
    private readonly IChatClientFactory _chatClientFactory = chatClientFactory;

    /// <summary>
    /// 创建自动交易使用的 <see cref="TradingAgent"/>；账户与策略工具由调用方给出，其余从 <see cref="MarketType.Crypto"/> 解析。
    /// </summary>
    public AIAgent CreateAutomationAgent(ITradingExecutionTools executionTools, IStrategyTools strategyTools)
    {
        var chatClient = _chatClientFactory.CreateClient();
        var tools = ResolveToolsFor(typeof(TradingAgent), MarketType.Crypto, new Dictionary<Type, object>
        {
            [typeof(ITradingExecutionTools)] = executionTools,
            [typeof(IStrategyTools)] = strategyTools
        });

        var agent = (AIAgent)ActivatorUtilities.CreateInstance(
            ServiceProvider, typeof(TradingAgent), chatClient, tools);

        Logger.LogInformation("成功创建自动交易 Agent（只读工具；下单由 TradeExecutor 统一风控执行）");
        return WrapWithTokenTracking(agent);
    }

    /// <inheritdoc />
    protected override void OnToolMissing(Type agentType, Type toolInterfaceType, MarketType marketType)
    {
        // 交易 Agent 工具缺失视为致命错误，直接抛异常
        throw new InvalidOperationException(
            $"{agentType.Name} 所需的工具 {toolInterfaceType.Name} 未注册（{marketType}）");
    }
}
