using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.TokenManagement;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Settings;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
[TestCategory("Unit")]
public sealed class PredictionAnalysisServiceTest
{
    private const string ValidResultJson = """
        {
          "subject": "Fed 降息",
          "marketImpliedProbability": 0.65,
          "estimatedFairProbability": 0.72,
          "edge": 0.07,
          "verdict": "Undervalued",
          "confidencePercentage": 68,
          "recommendation": "市场定价略低于合理概率，可关注该 outcome，但需留意价差与流动性风险。",
          "keyDrivers": ["事件规则清晰", "盘口价差较小"],
          "risks": ["关键数据和结算来源尚未完全验证"],
          "dataGaps": [],
          "resolutionAssessment": "结算规则与截止时间清晰可核对。",
          "liquidityAssessment": "盘口有连续买卖报价且价差可控。",
          "reasoningSummary": "基于事件规则、盘口中间价与近期概率历史综合判断，当前市场隐含概率略低于估计合理概率。"
        }
        """;

    private static readonly PredictionAnalysisRequest Request = new()
    {
        EventId = "770451",
        EventSlug = "fed-decision",
        EventTitle = "Fed Decision in January?",
        EventDescription = "Event rules",
        ResolutionSource = "https://example.com",
        MarketId = "0xabc",
        MarketQuestion = "Will the Fed cut rates?",
        OutcomeIndex = 0,
        OutcomeName = "Yes",
        OutcomeId = "token-1",
        OutcomePrice = 0.65m,
        BestBid = 0.64m,
        BestAsk = 0.66m,
        Spread = 0.02m,
        Liquidity = 12345.6m
    };

    [TestMethod]
    public async Task AnalyzeAsync_CreatesPredictionAnalystWithContextAndParsesResult()
    {
        Type? capturedType = null;
        AIContextProvider[]? capturedProviders = null;
        string? capturedPrompt = null;
        var chatClient = new StubChatClient(ValidResultJson, messages =>
        {
            capturedPrompt = string.Join("\n", messages.Select(message => message.Text));
        });
        var agentFactory = new Mock<IAnalystAgentFactory>();
        agentFactory.Setup(factory => factory.CreateAnalyst(
                It.IsAny<Type>(), It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns((Type type, ChatClientRuntime _, AIContextProvider[]? providers, IEnumerable<AITool>? _, Action<Exception>? _) =>
            {
                capturedType = type;
                capturedProviders = providers;
                return new ChatClientAgent(chatClient, new ChatClientAgentOptions { Name = "PredictionAnalyst" });
            });
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns(new ChatClientRuntime(
                new StubChatClient("unused"),
                "Test",
                "test-model",
                "http://localhost",
                "fingerprint",
                StructuredOutputMode.JsonObject));
        var service = CreateService(agentFactory.Object, chatClientFactory.Object);

        var run = await service.AnalyzeAsync(Request);

        Assert.AreEqual(typeof(PredictionAnalystAgent), capturedType);
        Assert.IsNotNull(capturedProviders);
        Assert.HasCount(1, capturedProviders);
        Assert.IsNotNull(capturedPrompt);
        Assert.Contains(Request.MarketId, capturedPrompt);
        Assert.Contains(Request.OutcomeId, capturedPrompt);
        Assert.AreEqual(PredictionVerdict.Undervalued, run.Result.Verdict);
        Assert.AreEqual(0.72m, run.Result.EstimatedFairProbability);
        Assert.AreEqual(68f, run.Result.ConfidencePercentage);
        Assert.HasCount(2, run.Result.KeyDrivers);
        Assert.AreEqual(("Test", "test-model"), (run.ProviderId, run.ModelId), "记录决策时需要知道实际使用的模型");
    }

    [TestMethod]
    public async Task AnalyzeAsync_NonJsonReply_ThrowsJsonException()
    {
        var service = CreateService("not a json response");

        await Assert.ThrowsExactlyAsync<JsonException>(() => service.AnalyzeAsync(Request));
    }

    [TestMethod]
    public async Task AnalyzeAsync_InvalidStructuredResult_ThrowsInvalidOperationException()
    {
        var service = CreateService("""
            {
              "subject": "x",
              "estimatedFairProbability": 2,
              "verdict": "Undervalued",
              "confidencePercentage": 120,
              "recommendation": "short",
              "keyDrivers": [],
              "risks": [],
              "resolutionAssessment": "",
              "liquidityAssessment": "",
              "reasoningSummary": "short"
            }
            """);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.AnalyzeAsync(Request));
    }

    private static PredictionAnalysisService CreateService(string replyText)
    {
        var agentFactory = new Mock<IAnalystAgentFactory>();
        agentFactory.Setup(factory => factory.CreateAnalyst(
                It.IsAny<Type>(), It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns(() => new ChatClientAgent(
                new StubChatClient(replyText),
                new ChatClientAgentOptions { Name = "PredictionAnalyst" }));
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns(new ChatClientRuntime(
                new StubChatClient("unused"),
                "Test",
                "test-model",
                "http://localhost",
                "fingerprint",
                StructuredOutputMode.JsonObject));
        return CreateService(agentFactory.Object, chatClientFactory.Object);
    }

    private static PredictionAnalysisService CreateService(
        IAnalystAgentFactory agentFactory,
        IChatClientFactory chatClientFactory,
        UserSetting? setting = null)
    {
        var userSettingService = new Mock<IUserSettingService>();
        userSettingService.SetupGet(service => service.CurrentSetting).Returns(setting ?? new UserSetting());
        return new PredictionAnalysisService(
            agentFactory,
            chatClientFactory,
            new TokenUsageRecorder(),
            userSettingService.Object,
            NullLogger<PredictionAnalysisService>.Instance);
    }

    private static ChatClientRuntime CreateRuntime(string modelId) =>
        new(
            new StubChatClient("unused"),
            "Test",
            modelId,
            "http://localhost",
            "fingerprint",
            StructuredOutputMode.JsonObject);

    private static Mock<IAnalystAgentFactory> CreateAgentFactoryCapture(
        string replyText,
        Action<ChatClientRuntime> onCreated)
    {
        var agentFactory = new Mock<IAnalystAgentFactory>();
        agentFactory.Setup(factory => factory.CreateAnalyst(
                It.IsAny<Type>(), It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns((Type _, ChatClientRuntime runtime, AIContextProvider[]? _, IEnumerable<AITool>? _, Action<Exception>? _) =>
            {
                onCreated(runtime);
                return new ChatClientAgent(
                    new StubChatClient(replyText),
                    new ChatClientAgentOptions { Name = "PredictionAnalyst" });
            });
        return agentFactory;
    }

    [TestMethod]
    public async Task AnalyzeAsync_UsesRoleAssignedModelWhenConfigured()
    {
        var setting = new UserSetting { ProviderId = "Test" };
        AnalystModelAssignment.SetAssignedModelId(
            setting, "Test", nameof(PredictionAnalystAgent), "assigned-model");
        ChatClientRuntime? capturedRuntime = null;
        var agentFactory = CreateAgentFactoryCapture(ValidResultJson, runtime => capturedRuntime = runtime);
        var defaultRuntime = CreateRuntime("test-model");
        var assignedRuntime = CreateRuntime("assigned-model");
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns((string? modelId) => modelId == "assigned-model" ? assignedRuntime : defaultRuntime);
        var service = CreateService(agentFactory.Object, chatClientFactory.Object, setting);

        var run = await service.AnalyzeAsync(Request);

        Assert.AreSame(assignedRuntime, capturedRuntime);
        Assert.AreEqual("assigned-model", run.ModelId);
        chatClientFactory.Verify(factory => factory.CreateRuntime("assigned-model"), Times.Once);
    }

    [TestMethod]
    public async Task AnalyzeAsync_FallsBackToDefaultModelWhenAssignedModelUnavailable()
    {
        var setting = new UserSetting { ProviderId = "Test" };
        AnalystModelAssignment.SetAssignedModelId(
            setting, "Test", nameof(PredictionAnalystAgent), "broken-model");
        ChatClientRuntime? capturedRuntime = null;
        var agentFactory = CreateAgentFactoryCapture(ValidResultJson, runtime => capturedRuntime = runtime);
        var defaultRuntime = CreateRuntime("test-model");
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns((string? modelId) => modelId == "broken-model"
                ? throw new InvalidOperationException("unavailable")
                : defaultRuntime);
        var service = CreateService(agentFactory.Object, chatClientFactory.Object, setting);

        var run = await service.AnalyzeAsync(Request);

        Assert.AreEqual(PredictionVerdict.Undervalued, run.Result.Verdict);
        Assert.AreEqual("test-model", run.ModelId, "指定模型不可用时回退默认模型，记录的应是实际使用的那个");
        Assert.AreSame(defaultRuntime, capturedRuntime);
    }

    [TestMethod]
    public async Task ScanEventAsync_UsesScanRoleAssignedModelWhenConfigured()
    {
        var setting = new UserSetting { ProviderId = "Test" };
        AnalystModelAssignment.SetAssignedModelId(
            setting, "Test", nameof(PredictionScanAnalystAgent), "scan-model");
        var agentFactory = CreateAgentFactoryCapture("not a json response", _ => { });
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns((string? modelId) => CreateRuntime(modelId ?? "test-model"));
        var service = CreateService(agentFactory.Object, chatClientFactory.Object, setting);
        var scanRequest = new PredictionEventScanRequest
        {
            EventId = "770451",
            EventSlug = "fed-decision",
            EventTitle = "Fed Decision in January?",
            Markets = []
        };

        await Assert.ThrowsExactlyAsync<JsonException>(() => service.ScanEventAsync(scanRequest));

        chatClientFactory.Verify(factory => factory.CreateRuntime("scan-model"), Times.Once);
    }

    private sealed class StubChatClient(
        string replyText,
        Action<IEnumerable<ChatMessage>>? onRequest = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            onRequest?.Invoke(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, replyText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
