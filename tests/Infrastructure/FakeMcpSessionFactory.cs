using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Mcp;
using Microsoft.Extensions.AI;

namespace TestMarketAssistant.Infrastructure;

/// <summary>
/// MCP 客户端会话工厂替身：按服务器名给出各自的工具集（工具名 → 固定返回值），
/// <c>brokenServers</c> 中的服务器模拟连接失败。让测试不必启动真实的 MCP 进程或网络连接。
/// </summary>
internal sealed class FakeMcpSessionFactory(
    Dictionary<string, Dictionary<string, string>> toolsByServer,
    string[]? brokenServers = null) : IMcpClientSessionFactory
{
    public Task<IMcpClientSession> CreateAsync(MCPServerConfig config, CancellationToken cancellationToken)
    {
        if (brokenServers?.Contains(config.Name) == true)
            throw new InvalidOperationException($"{config.Name} 连接失败");

        IReadOnlyList<AITool> tools =
        [
            .. toolsByServer[config.Name].Select(tool => AIFunctionFactory.Create(
                (Func<string>)(() => tool.Value),
                new AIFunctionFactoryOptions { Name = tool.Key }))
        ];
        return Task.FromResult<IMcpClientSession>(new FixedToolsSession(tools));
    }

    private sealed class FixedToolsSession(IReadOnlyList<AITool> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<AITool>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult(tools);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
