using System.Reflection;
using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.Analysts.Attributes;
using MarketAssistant.Agents.Middleware;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Services.Market;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Infrastructure.Factories;

/// <summary>
/// Agent 工厂基类：封装基于 RequiresToolsAttribute 的工具解析和 Token 追踪中间件附加。
/// </summary>
public abstract class AgentFactoryBase(
    IServiceProvider serviceProvider,
    TokenTrackingMiddleware tokenTracking,
    ILogger logger)
{
    protected readonly IServiceProvider ServiceProvider = serviceProvider;
    protected readonly TokenTrackingMiddleware TokenTracking = tokenTracking;
    protected readonly ILogger Logger = logger;

    /// <summary>
    /// 基于 agentType 上的 <see cref="RequiresToolsAttribute"/> 与指定市场类型解析工具列表。
    /// <paramref name="toolOverrides"/> 按工具接口类型直接提供实例（如随交易环境创建的工具），未覆盖的从 Keyed 注册解析。
    /// </summary>
    protected IList<AITool> ResolveToolsFor(
        Type agentType,
        MarketType marketType,
        IReadOnlyDictionary<Type, object>? toolOverrides = null)
    {
        var tools = new List<AITool>();
        var resolvedCount = 0;

        var toolAttributes = agentType.GetCustomAttributes<RequiresToolsAttribute>().ToList();
        foreach (var attr in toolAttributes)
        {
            var toolService = toolOverrides is not null && toolOverrides.TryGetValue(attr.ToolInterfaceType, out var overridden)
                ? overridden
                : ServiceProvider.GetKeyedService(attr.ToolInterfaceType, marketType);
            if (toolService is IToolsProvider provider)
            {
                var providerTools = provider.GetFunctions().ToList();

                foreach (var tool in providerTools)
                {
                    Logger.LogDebug(
                        "解析 Agent 专业工具: {AgentType}, 市场: {Market}, Tool: {ToolName}, RuntimeType: {RuntimeType}",
                        agentType.Name,
                        marketType,
                        tool.Name,
                        tool.GetType().FullName);
                }

                tools.AddRange(providerTools);
                resolvedCount++;
            }
            else
            {
                OnToolMissing(agentType, attr.ToolInterfaceType, marketType);
            }
        }

        if (resolvedCount != toolAttributes.Count)
        {
            Logger.LogError(
                "{AgentType} 缺少 {Missing}/{Total} 个工具（市场: {Market}）",
                agentType.Name, toolAttributes.Count - resolvedCount, toolAttributes.Count, marketType);
        }

        return tools;
    }

    /// <summary>
    /// 工具未找到时的回调，子类可重写以决定是抛异常还是仅记录日志。
    /// </summary>
    protected virtual void OnToolMissing(Type agentType, Type toolInterfaceType, MarketType marketType)
    {
        Logger.LogError(
            "未找到 Agent {AgentType} 所需的工具 {ToolType}（市场: {Market}），分析能力可能受限",
            agentType.Name, toolInterfaceType.Name, marketType);
    }

    /// <summary>
    /// 通过 MAF Builder 模式附加 Token 追踪中间件，返回包装后的 Agent。
    /// 子类可链式追加更多中间件。
    /// </summary>
    /// <remarks>
    /// 管道顺序契约：TokenTracking 必须位于失败隔离（<see cref="AIAgentFailureIsolation"/>）的
    /// 内层——Token 熔断抛出的异常要被外层失败隔离转换为失败标记消息，实现"熔断 → 降级"而非
    /// "熔断 → 中断整次分析"。禁止在本方法之后再包一层会吞掉或重抛异常的中间件。
    /// </remarks>
    protected AIAgent WrapWithTokenTracking(AIAgent agent)
    {
        return agent
            .AsBuilder()
            .Use(
                runFunc: TokenTracking.InvokeAsync,
                runStreamingFunc: TokenTracking.InvokeStreamingAsync)
            .Build();
    }
}
