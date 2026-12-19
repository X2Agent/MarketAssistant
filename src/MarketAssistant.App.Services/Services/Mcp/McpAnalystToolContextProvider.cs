using MarketAssistant.Agents;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Agents.Analysts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MarketAssistant.Services.Mcp;

/// <summary>
/// 把用户在 MCP 页勾选给某位分析师的数据服务器工具注入该分析师。与对话侧的 <see cref="McpToolContextProvider"/>
/// 同为 AIContextProvider 机制，区别是按分析师类名选服务器，而不是按服务器分类。
/// 工具返回值一律包进 <see cref="ExternalDataFence"/>：它们来自用户自配的第三方服务，只能当数据，不能当指令。
/// 这些工具不在分析师构造时的内置工具列表里，所以不计入必调工具闸门——MCP 失败既不会阻断分析，
/// 也不会被当作内置工具的成功调用。
/// </summary>
public sealed class McpAnalystToolContextProvider : AIContextProvider
{
    private readonly McpService _mcpService;
    private readonly IReadOnlyList<MCPServerConfig> _servers;

    private McpAnalystToolContextProvider(McpService mcpService, IReadOnlyList<MCPServerConfig> servers)
    {
        _mcpService = mcpService;
        _servers = servers;
    }

    /// <summary>
    /// 为指定分析师创建提供者。协调分析师只整合各分析师的结论，不接入 MCP；
    /// 没有已启用的服务器勾选该分析师时返回 null（不附加提供者，行为与未配置完全一致）。
    /// </summary>
    public static McpAnalystToolContextProvider? CreateForAnalyst(McpService mcpService, Type analystType)
    {
        if (analystType == typeof(CoordinatorAnalystAgent))
            return null;

        var servers = mcpService.GetEnabledConfigs()
            .Where(config => config.AnalystTargets.Contains(analystType.Name))
            .ToList();
        return servers.Count == 0 ? null : new McpAnalystToolContextProvider(mcpService, servers);
    }

    protected override async ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context,
        CancellationToken cancellationToken)
    {
        var ownedTools = await _mcpService.GetOwnedAIToolsAsync(_servers, cancellationToken);

        var tools = new List<AITool>();
        foreach (var (serverName, tool) in ownedTools)
            tools.Add(new FencedMcpFunction(serverName, (AIFunction)tool));

        return new AIContext { Tools = tools };
    }

    /// <summary>包装 MCP 工具：返回值序列化后套上“数据而非指令”围栏，说明文案带服务器名与工具名，便于报告引用来源。</summary>
    private sealed class FencedMcpFunction(string serverName, AIFunction inner) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            var content = JsonSerializer.Serialize(result, JsonSerializerOptions);
            return ExternalDataFence.Wrap(content, $"MCP 服务器“{serverName}”的工具 {Name} 返回的待分析数据");
        }
    }
}
