using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Infrastructure.Providers;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.AI;
using Moq;

namespace TestMarketAssistant.Infrastructure;

[TestClass]
public class ChatClientFactoryTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_SameConfiguration_ShouldReuseClient()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;

        var first = factory.CreateRuntime();
        var second = factory.CreateRuntime();

        Assert.AreSame(first.Client, second.Client);
        Assert.AreEqual(first.ConfigurationFingerprint, second.ConfigurationFingerprint);
        Assert.AreEqual(StructuredOutputMode.JsonObject, first.StructuredOutputMode);
        Assert.AreEqual(first.StructuredOutputMode, second.StructuredOutputMode);
        Assert.HasCount(1, fixture.Factory.CreatedRequests);
        Assert.AreEqual(
            new ClientCreationRequest("DeepSeek", "model-a", "secret-1", "https://api.deepseek.com"),
            fixture.Factory.CreatedRequests[0]);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_ModelChanged_ShouldKeepOldClientAliveUntilFactoryDisposal()
    {
        var fixture = CreateFixture();
        var factory = fixture.Factory;

        var first = factory.CreateRuntime();
        fixture.Setting.ProviderModelIds["DeepSeek"] = "model-b";
        var second = factory.CreateRuntime();

        Assert.AreNotSame(first.Client, second.Client);
        Assert.AreNotEqual(first.ConfigurationFingerprint, second.ConfigurationFingerprint);
        fixture.Factory.CreatedClients[0].Verify(x => x.Dispose(), Times.Never);
        fixture.Factory.CreatedClients[1].Verify(x => x.Dispose(), Times.Never);

        factory.Dispose();

        fixture.Factory.CreatedClients[0].Verify(x => x.Dispose(), Times.Once);
        fixture.Factory.CreatedClients[1].Verify(x => x.Dispose(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_ApiKeyChanged_ShouldCreateNewRuntimeWithoutExposingSecret()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;

        var first = factory.CreateRuntime();
        fixture.Setting.ProviderApiKeys[fixture.Setting.ProviderId] = "secret-2";
        var second = factory.CreateRuntime();

        Assert.AreNotSame(first.Client, second.Client);
        Assert.AreNotEqual(first.ConfigurationFingerprint, second.ConfigurationFingerprint);
        Assert.IsFalse(first.ConfigurationFingerprint.Contains("secret-1", StringComparison.Ordinal));
        Assert.IsFalse(second.ConfigurationFingerprint.Contains("secret-2", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_RemoteModelWithoutApiKey_ShouldExplainProviderAndModelRequirement()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderApiKeys.Clear();
        using var factory = fixture.Factory;

        var exception = Assert.ThrowsExactly<FriendlyException>(() => factory.CreateRuntime());

        Assert.Contains("DeepSeek", exception.Message);
        Assert.Contains("model-a", exception.Message);
        Assert.Contains("API Key", exception.Message);
        Assert.HasCount(0, fixture.Factory.CreatedRequests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_OpenCodeZenFreeModel_ShouldFailAsUnsupportedProtocol()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "OpenCodeZen";
        fixture.Setting.ProviderModelIds["OpenCodeZen"] = "deepseek-v4-flash-free";
        fixture.Setting.ProviderApiKeys["OpenCodeZen"] = "configured-key";
        using var factory = fixture.Factory;

        var exception = Assert.ThrowsExactly<FriendlyException>(() => factory.CreateRuntime());

        Assert.Contains("API 协议尚未接入", exception.Message);
        Assert.HasCount(0, fixture.Factory.CreatedRequests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_OpenCodeZenPaidModelWithoutApiKey_ShouldRequireKey()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "OpenCodeZen";
        fixture.Setting.ProviderModelIds["OpenCodeZen"] = "deepseek-v4-flash";
        fixture.Setting.ProviderApiKeys.Clear();
        using var factory = fixture.Factory;

        var exception = Assert.ThrowsExactly<FriendlyException>(() => factory.CreateRuntime());

        Assert.Contains("OpenCode Zen", exception.Message);
        Assert.Contains("API Key", exception.Message);
        Assert.HasCount(0, fixture.Factory.CreatedRequests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_OpenCodeZenPaidModelWithKey_ShouldInjectKey()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "OpenCodeZen";
        fixture.Setting.ProviderModelIds["OpenCodeZen"] = "deepseek-v4-flash";
        fixture.Setting.ProviderApiKeys["OpenCodeZen"] = "configured-key";
        using var factory = fixture.Factory;

        factory.CreateRuntime();

        Assert.AreEqual("configured-key", fixture.Factory.CreatedRequests.Single().ApiKey);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_UnsupportedOpenCodeZenProtocol_ShouldFailBeforeClientCreation()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "OpenCodeZen";
        fixture.Setting.ProviderModelIds["OpenCodeZen"] = "gpt-5.6-sol";
        fixture.Setting.ProviderApiKeys["OpenCodeZen"] = "secret";
        using var factory = fixture.Factory;

        var exception = Assert.ThrowsExactly<FriendlyException>(() => factory.CreateRuntime());

        Assert.Contains("API 协议尚未接入", exception.Message);
        Assert.HasCount(0, fixture.Factory.CreatedRequests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_AfterDisposal_ShouldThrow()
    {
        var fixture = CreateFixture();
        fixture.Factory.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => fixture.Factory.CreateRuntime());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_ManyDistinctConfigurations_ShouldNotRejectOrEvictLiveClients()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;
        const int configurationCount = 64;

        for (var index = 0; index < configurationCount; index++)
        {
            fixture.Setting.ProviderModelIds["DeepSeek"] = $"model-{index}";
            factory.CreateRuntime();
        }

        Assert.HasCount(configurationCount, fixture.Factory.CreatedClients);
        foreach (var client in fixture.Factory.CreatedClients)
            client.Verify(x => x.Dispose(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_WithModelIdOverride_ShouldUseOverrideInsteadOfActiveModel()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;

        var runtime = factory.CreateRuntime("cheap-model");

        Assert.AreEqual("cheap-model", runtime.ModelId);
        Assert.AreEqual("cheap-model", fixture.Factory.CreatedRequests.Single().ModelId);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_WithNullModelIdOverride_ShouldFallBackToActiveModel()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;

        var runtime = factory.CreateRuntime(null);

        Assert.AreEqual("model-a", runtime.ModelId);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_DifferentModelOverrides_ShouldProduceDistinctFingerprints()
    {
        var fixture = CreateFixture();
        using var factory = fixture.Factory;

        var strong = factory.CreateRuntime("strong-model");
        var cheap = factory.CreateRuntime("cheap-model");

        Assert.AreNotEqual(strong.ConfigurationFingerprint, cheap.ConfigurationFingerprint);
        Assert.AreNotSame(strong.Client, cheap.Client);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_FixedEndpointProviderWithStoredOverride_ShouldIgnoreOverride()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderEndpoints["DeepSeek"] = "https://proxy.example.com/v1/";
        using var factory = fixture.Factory;

        factory.CreateRuntime();

        Assert.AreEqual(
            "https://api.deepseek.com",
            fixture.Factory.CreatedRequests.Single().Endpoint);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_OllamaWithoutConfiguredEndpoint_ShouldUseOfficialDefaultEndpoint()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "Ollama";
        fixture.Setting.ProviderModelIds["Ollama"] = "qwen3:8b";
        fixture.Setting.ProviderApiKeys.Clear();
        using var factory = fixture.Factory;

        factory.CreateRuntime();

        Assert.AreEqual(
            "http://localhost:11434",
            fixture.Factory.CreatedRequests.Single().Endpoint);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_CustomProviderWithoutEndpoint_ShouldReturnFriendlyConfigurationError()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "Custom";
        fixture.Setting.ProviderModelIds["Custom"] = "model-a";
        fixture.Setting.ProviderApiKeys["Custom"] = "secret";
        using var factory = fixture.Factory;

        var exception = Assert.ThrowsExactly<FriendlyException>(() => factory.CreateRuntime());

        Assert.Contains("API Base URL", exception.Message);
        Assert.HasCount(0, fixture.Factory.CreatedRequests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_OpenAIModernModel_ShouldExposeJsonSchemaMode()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "OpenAI";
        fixture.Setting.ProviderModelIds["OpenAI"] = "gpt-4o-mini";
        fixture.Setting.ProviderApiKeys["OpenAI"] = "secret";
        using var factory = fixture.Factory;

        var runtime = factory.CreateRuntime();

        Assert.AreEqual(StructuredOutputMode.JsonSchema, runtime.StructuredOutputMode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_CustomEndpoint_ShouldExposeTextMode()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "Custom";
        fixture.Setting.ProviderModelIds["Custom"] = "unknown-model";
        fixture.Setting.ProviderEndpoints["Custom"] = "https://custom.example.com/v1";
        fixture.Setting.ProviderApiKeys["Custom"] = "secret";
        using var factory = fixture.Factory;

        var runtime = factory.CreateRuntime();

        Assert.AreEqual(StructuredOutputMode.Text, runtime.StructuredOutputMode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CreateRuntime_LocalProviderWithoutApiKey_ShouldCreateClient()
    {
        var fixture = CreateFixture();
        fixture.Setting.ProviderId = "Ollama";
        fixture.Setting.ProviderModelIds["Ollama"] = "qwen3:8b";
        fixture.Setting.ProviderEndpoints["Ollama"] = "http://localhost:11434";
        fixture.Setting.ProviderApiKeys.Clear();
        using var factory = fixture.Factory;

        var runtime = factory.CreateRuntime();

        Assert.AreEqual("Ollama", runtime.ProviderId);
        Assert.AreEqual("qwen3:8b", runtime.ModelId);
        Assert.AreEqual(StructuredOutputMode.JsonObject, runtime.StructuredOutputMode);
        Assert.AreEqual(
            new ClientCreationRequest("Ollama", "qwen3:8b", string.Empty, "http://localhost:11434"),
            fixture.Factory.CreatedRequests.Single());
    }

    private static Fixture CreateFixture()
    {
        var setting = new UserSetting
        {
            ProviderId = "DeepSeek",
            ProviderModelIds = new Dictionary<string, string> { ["DeepSeek"] = "model-a" },
            ProviderEndpoints = new Dictionary<string, string> { ["DeepSeek"] = "https://api.deepseek.com" },
            ProviderApiKeys = new Dictionary<string, string> { ["DeepSeek"] = "secret-1" }
        };

        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(x => x.CurrentSetting).Returns(setting);
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        return new Fixture(
            new TestableChatClientFactory(settingService.Object, httpClientFactory.Object),
            setting);
    }

    private sealed record Fixture(TestableChatClientFactory Factory, UserSetting Setting);

    private sealed class TestableChatClientFactory(
        IUserSettingService userSettingService,
        IHttpClientFactory httpClientFactory)
        : ChatClientFactory(userSettingService, httpClientFactory)
    {
        public List<ClientCreationRequest> CreatedRequests { get; } = [];
        public List<Mock<IChatClient>> CreatedClients { get; } = [];

        protected override IChatClient CreateClient(
            ModelProvider provider,
            string modelId,
            string apiKey,
            string endpoint)
        {
            CreatedRequests.Add(new ClientCreationRequest(provider.Id, modelId, apiKey, endpoint));
            var client = new Mock<IChatClient>();
            CreatedClients.Add(client);
            return client.Object;
        }
    }
}

internal sealed record ClientCreationRequest(
    string ProviderId,
    string ModelId,
    string ApiKey,
    string Endpoint);
