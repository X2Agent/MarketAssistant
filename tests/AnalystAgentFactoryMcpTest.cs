using MarketAssistant.Agents.Middleware;
using MarketAssistant.Agents.PromptConfiguration;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Mcp;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant;

/// <summary>
/// MCP 数据源进入分析师的接线回归：用户在 MCP 页勾选的服务器工具，必须出现在被勾选分析师的模型请求里，
/// 而别的分析师、未勾选任何分析师的旧配置都不受影响。提供者本身的行为见 McpAnalystToolContextProviderTest。
/// </summary>
[TestClass]
public sealed class AnalystAgentFactoryMcpTest : BaseAgentTest
{
    private const string McpToolName = "get_protocol_tvl";

    private readonly TemporaryDirectory _directory = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        // 与 AnalystAgentFactoryMiddlewareOrderTest 相同：技能扫描需要输出目录下存在 skills 目录
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "skills"));
    }

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateAnalyst_WhenServerTargetsAnalyst_ShouldOfferMcpToolToThatAnalystOnly()
    {
        await using var mcpService = CreateMcpService([nameof(FinancialAnalystAgent)]);
        var factory = CreateFactory(mcpService);

        var targeted = await CollectOfferedToolNamesAsync(factory, typeof(FinancialAnalystAgent));
        var other = await CollectOfferedToolNamesAsync(factory, typeof(TechnicalAnalystAgent));

        Assert.Contains(McpToolName, targeted);
        Assert.DoesNotContain(McpToolName, other);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateAnalyst_WhenNoAnalystTargeted_ShouldOfferBuiltInToolsOnly()
    {
        // 空勾选即旧配置：分析师的工具集与未配置 MCP 时完全一致
        await using var mcpService = CreateMcpService([]);
        var factory = CreateFactory(mcpService);

        var offered = await CollectOfferedToolNamesAsync(factory, typeof(FinancialAnalystAgent));

        Assert.IsNotEmpty(offered, "内置工具应照常提供，否则本测试的未出现断言没有意义");
        Assert.DoesNotContain(McpToolName, offered);
    }

    private McpService CreateMcpService(string[] analystTargets)
    {
        var configService = TestConfigServices.CreateMcpServerConfigService(_directory);
        configService.AddOrUpdateConfig(new MCPServerConfig
        {
            Id = "defi-data",
            Name = "defi-data",
            Command = "fake-command",
            Category = "finance",
            AllowAllTools = true,
            AnalystTargets = [.. analystTargets]
        });

        return new McpService(
            NullLogger<McpService>.Instance,
            new McpToolAuditLogger(NullLogger<McpToolAuditLogger>.Instance),
            configService,
            new FakeMcpSessionFactory(new() { ["defi-data"] = new() { [McpToolName] = "tvl" } }));
    }

    private AnalystAgentFactory CreateFactory(McpService mcpService)
    {
        return new AnalystAgentFactory(
            _serviceProvider,
            _serviceProvider.GetRequiredService<MarketContext>(),
            _serviceProvider.GetRequiredService<AgentSkillsProvider>(),
            _serviceProvider.GetRequiredService<AnalystPromptLoader>(),
            _serviceProvider.GetRequiredService<TokenTrackingMiddleware>(),
            mcpService,
            _serviceProvider.GetRequiredService<ILogger<AnalystAgentFactory>>());
    }

    /// <summary>运行一轮分析并记录模型请求里带的工具名；模型不调用内置工具会让闸门判本轮失败，这里只关心请求内容。</summary>
    private static async Task<List<string>> CollectOfferedToolNamesAsync(AnalystAgentFactory factory, Type analystType)
    {
        var recorder = new ToolRecordingChatClient();
        var runtime = new ChatClientRuntime(
            recorder,
            "UnitTest",
            "unit-test-model",
            "https://unittest.local",
            "unit-test-fingerprint",
            StructuredOutputMode.JsonObject);

        var agent = factory.CreateAnalyst(analystType, runtime, onAnalysisFailed: _ => { });
        await agent.RunAsync([new ChatMessage(ChatRole.User, "分析 600519")]);

        return recorder.OfferedToolNames;
    }

    private sealed class ToolRecordingChatClient : IChatClient
    {
        public List<string> OfferedToolNames { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            OfferedToolNames.AddRange((options?.Tools ?? []).Select(tool => tool.Name));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "无需工具即可作答")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
