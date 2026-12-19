using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant;

/// <summary>
/// Agent Framework 测试基类
/// 环境变量：缺失时对应测试标记跳过，确保真实场景验证
/// </summary>
public class BaseAgentTest
{
    protected ILogger? _logger;
    protected IServiceProvider _serviceProvider = null!;
    protected IChatClientFactory _chatClientFactory = null!;
    protected IAnalystAgentFactory _analystAgentFactory = null!;
    protected IHttpClientFactory _httpClientFactory = null!;
    protected IUserSettingService _userSettingService = null!;
    private TemporaryDirectory? _mcpDirectory;

    /// <summary>
    /// 环境中是否配置了真实 LLM API Key
    /// </summary>
    protected bool IsLlmAvailable { get; private set; }

    [TestInitialize]
    public void BaseInitialize()
    {
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
        });
        _logger = loggerFactory.CreateLogger<BaseAgentTest>();

        _serviceProvider = CreateServiceProvider();
        _chatClientFactory = _serviceProvider.GetRequiredService<IChatClientFactory>();
        _analystAgentFactory = _serviceProvider.GetRequiredService<IAnalystAgentFactory>();
        _httpClientFactory = _serviceProvider.GetRequiredService<IHttpClientFactory>();
        _userSettingService = _serviceProvider.GetRequiredService<IUserSettingService>();
    }

    /// <summary>
    /// 断言真实 LLM API Key 已配置（缺失则标记跳过）
    /// </summary>
    protected void RequireLlm()
    {
        if (!IsLlmAvailable)
        {
            Assert.Inconclusive("OPENAI_API_KEY 环境变量未配置，跳过真实 LLM 场景验证");
        }
    }

    protected IServiceProvider CreateServiceProvider()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
        var zhiTuApiToken = Environment.GetEnvironmentVariable("ZHITU_API_TOKEN") ?? "";
        var searchApiKey = Environment.GetEnvironmentVariable("WEB_SEARCH_API_KEY") ?? "";
        var embeddingApiKey = Environment.GetEnvironmentVariable("JINA_API_KEY") ?? "";

        IsLlmAvailable = !string.IsNullOrEmpty(apiKey);

        var modelId = "deepseek-ai/DeepSeek-V3.2";

        services.AddApplicationServices();

        // 必须在 AddApplicationServices 之后注册，覆盖其内部的真实 UserSettingService
        var testUserSetting = new UserSetting
        {
            ProviderId = "SiliconFlow",
            ZhiTuApiToken = zhiTuApiToken,
            ProviderModelIds = new Dictionary<string, string> { ["SiliconFlow"] = modelId },
            EmbeddingModelId = "jina-embeddings-v5-text-small",
            EmbeddingEndpoint = "https://api.jina.ai",
            EmbeddingApiKey = embeddingApiKey,
            ProviderApiKeys = new Dictionary<string, string> { ["SiliconFlow"] = apiKey },
            EnabledAnalystRoles = new Dictionary<string, bool>
            {
                { "FinancialAnalystAgent", true },
                { "MarketSentimentAnalystAgent", false },
                { "TechnicalAnalystAgent", false },
                { "NewsEventAnalystAgent", true }
            },
            EnableWebSearch = !string.IsNullOrEmpty(searchApiKey),
            WebSearchApiKey = searchApiKey,
            WebSearchProvider = "Tavily",
            LoadKnowledge = true,
        };
        var userSettingServiceMock = new Mock<IUserSettingService>();
        userSettingServiceMock.Setup(x => x.CurrentSetting).Returns(testUserSetting);
        services.AddSingleton<IUserSettingService>(userSettingServiceMock.Object);

        // 分析师工厂与分析缓存依赖 MCP 配置：同样摘离真实 AppData 与系统钥匙串，
        // 否则无 keyring 的 CI 环境里默认构造会抛 SecureSettingsException，开发机上还会读到本机的 MCP 配置
        _mcpDirectory = new TemporaryDirectory();
        services.RemoveAll<MCPServerConfigService>();
        services.AddSingleton(TestConfigServices.CreateMcpServerConfigService(_mcpDirectory));

        // 注册 IEmbeddingGenerator（RAG 测试依赖），通过 IEmbeddingFactory 创建
        // 仅当配置了 Jina EmbeddingApiKey 时注册，避免无密钥场景下工厂构造抛异常
        if (!string.IsNullOrEmpty(embeddingApiKey))
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
            {
                var factory = sp.GetRequiredService<IEmbeddingFactory>();
                return factory.Create();
            });
        }

        return services.BuildServiceProvider();
    }

    [TestCleanup]
    public async Task BaseCleanupAsync()
    {
        switch (_serviceProvider)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }

        _mcpDirectory?.Dispose();
    }
}
