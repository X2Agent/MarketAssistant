using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Application;

namespace TestMarketAssistant;

/// <summary>
/// 市场分析降级行为测试：验证单个分析师失败时整次分析仍能产出报告，
/// 以及全部分析师失败时给出明确的失败原因。
/// </summary>
[TestClass]
public sealed class MarketAnalysisDegradationTest
{
    private const string CoordinatorArtifactToolName = "get_analyst_artifact";

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AnalyzeAsync_SingleAnalystFails_ShouldDegradeAndReturnReport()
    {
        // MAF Fan-In 管道存在时序性的消息路由丢失（1.19.0 仍未修复，证据见聚合器批次诊断日志；
        // 聚合器已增加有界宽限+降级发送兜底。与本降级逻辑无关的框架级缺陷，已单列跟进项）。
        // 此处用有界重试隔离该偶发，
        // 降级语义本身由 AnalysisAggregatorExecutorTest / AIAgentFailureIsolationTest 确定性覆盖。
        const int maxAttempts = 5;
        FriendlyException? lastFrameworkError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var workflow = CreateWorkflow(
                fundamentalFails: true,
                newsEventFails: false,
                out var coordinatorRequests,
                out var progressEvents,
                out var diagnosticLogs);

            try
            {
                var report = await workflow.AnalyzeAsync("000001", Guid.NewGuid());

                Assert.IsNotNull(report);
                Assert.IsNotNull(report.CoordinatorResult);
                Assert.IsFalse(string.IsNullOrWhiteSpace(report.CoordinatorResult.Summary));

                var texts = report.AnalystMessages.Select(message => message.Text ?? string.Empty).ToList();
                // P1-07 展示层修复：报告/侧边栏展示回填后的产物全文，内部摘要与系统指引（SystemNotice）不进入报告
                Assert.Contains(text => text.Contains("正常的新闻事件分析结论", StringComparison.Ordinal), texts,
                    $"存活分析师的产物全文应经回填进入报告\n--- 诊断日志 ---\n{string.Join("\n", diagnosticLogs.TakeLast(80))}");
                Assert.IsTrue(texts.All(text => !text.Contains("结论摘要", StringComparison.Ordinal) &&
                        !text.Contains("get_analyst_artifact", StringComparison.Ordinal)),
                    "系统内部说明与结论摘要不应进入报告展示层");
                Assert.Contains(text => AnalystFailureMessages.IsFailureMarker(text) &&
                        text.Contains("FundamentalAnalyst", StringComparison.Ordinal) &&
                        text.Contains(ThrowingChatClient.FailureReason, StringComparison.Ordinal), texts,
                    "失败分析师的失败标记应保留在报告消息中，供侧边栏渲染失败占位卡片");

                Assert.HasCount(1, coordinatorRequests, "协调分析师应被恰好调用一次");
                Assert.Contains(args => args.FailedAnalysts.Count > 0, progressEvents,
                    "UI 应收到分析师失败进度事件");

                // 终态一致性：以终态进度事件（IsInProgress = false）的快照为准。失败分析师必须保持
                // Failed 且同时出现在失败名单里，不能"显示已完成"与"出现在失败名单"同时成立。
                // 断言终态事件而非"最后一条含快照的事件"：中间事件由降级回调线程并发发布，
                // 到达顺序不保证（CI 慢机上曾出现滞后事件排在终态事件之后）。
                var terminalEvent = progressEvents.LastOrDefault(args => !args.IsInProgress);
                Assert.IsNotNull(terminalEvent, "应发布携带快照的终态进度事件");
                var fundamentalSnapshot = terminalEvent.Analysts.FirstOrDefault(
                    snapshot => snapshot.DisplayName.Contains("基本面", StringComparison.Ordinal));
                Assert.IsNotNull(fundamentalSnapshot,
                    $"终态事件应包含基本面分析师快照，实际: {string.Join(", ", terminalEvent.Analysts.Select(s => s.DisplayName))}");
                Assert.AreEqual(AnalystRunStatus.Failed, fundamentalSnapshot.Status,
                    $"失败分析师的终态应为 Failed，实际为 {fundamentalSnapshot.Status}");
                Assert.Contains(fundamentalSnapshot.DisplayName, terminalEvent.FailedAnalysts,
                    "终态事件的失败名单必须与该分析师快照状态一致");
                return;
            }
            catch (FriendlyException ex) when (
                ex.Message.Contains("综合报告生成环节异常", StringComparison.Ordinal) && attempt < maxAttempts)
            {
                // barrier 消息丢失的表现：分析师全部完成但聚合器未收齐 → 记录后重试
                lastFrameworkError = ex;
            }
        }

        Assert.Fail($"重试 {maxAttempts} 次后仍失败: {lastFrameworkError?.Message}");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AnalyzeAsync_AllAnalystsFail_ShouldThrowFriendlyException()
    {
        // 全部失败路径同样受 barrier 消息丢失影响，用有界重试保证最终到达全失败判定
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var workflow = CreateWorkflow(
                fundamentalFails: true,
                newsEventFails: true,
                out _,
                out _,
                out _);

            try
            {
                await workflow.AnalyzeAsync("000001", Guid.NewGuid());
            }
            catch (FriendlyException ex)
            {
                if (ex.Message.Contains("所有分析师均执行失败", StringComparison.Ordinal))
                {
                    Assert.Contains(ThrowingChatClient.FailureReason, ex.Message,
                        "终局报错应附带去重后的失败原因");
                    return;
                }

                if (attempt == maxAttempts)
                {
                    Assert.Fail($"预期全失败错误，实际: {ex.Message}");
                }
            }
        }

        Assert.Fail("全部分析师失败时必须抛出 FriendlyException");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AnalyzeAsync_CoordinatorReturnsNarrationJson_ShouldFailExplicitly()
    {
        // 事故复现回归：协调分析师返回"计划旁白"式 JSON（缺全部结论字段），
        // 必填字段校验拒绝解析 → 修复重试 → 仍失败 → 硬失败，不得降级伪造全默认值报告
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var workflow = CreateWorkflow(
                fundamentalFails: false,
                newsEventFails: false,
                out _,
                out _,
                out _,
                coordinatorReply: """{"analysis":"我将开始分析","step":1,"action":"调用工具获取数据"}""");

            try
            {
                await workflow.AnalyzeAsync("000001", Guid.NewGuid());
                Assert.Fail("协调分析师旁白 JSON 缺结论字段，工作流必须显式失败");
            }
            catch (FriendlyException ex)
            {
                if (ex.Message.Contains("执行失败", StringComparison.Ordinal) &&
                    ex.Message.Contains("不符合约束", StringComparison.Ordinal))
                {
                    return;
                }

                if (attempt == maxAttempts)
                {
                    Assert.Fail($"预期协调分析师硬失败错误，实际: {ex.Message}");
                }
            }
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AnalyzeAsync_CoordinatorRepairRetryAfterToolCall_ShouldCarryToolTrailAndPassGate()
    {
        // 回归：协调分析师首轮调用过工具但返回缺结论字段的 JSON，修复重试轮直接给出合法 JSON、不再调工具。
        // 重试必须携带首轮的工具往返——工具闸门据此放行（否则整个分析被误杀），模型也无需重新取数。
        const int maxAttempts = 5;
        FriendlyException? lastFrameworkError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var workflow = CreateWorkflow(
                fundamentalFails: false,
                newsEventFails: false,
                out var coordinatorRequests,
                out _,
                out _,
                createCoordinatorAgent: CreateToolUsingCoordinator);

            try
            {
                var report = await workflow.AnalyzeAsync("000001", Guid.NewGuid());

                Assert.IsNotNull(report.CoordinatorResult);
                Assert.AreEqual(7.5f, report.CoordinatorResult.OverallScore, "修复重试后应采用第二轮的合法结论");
                Assert.HasCount(3, coordinatorRequests, "首轮工具往返 + 缺字段结论 + 修复重试，共三次模型请求");
                var retryContents = coordinatorRequests[2].SelectMany(message => message.Contents).ToList();
                Assert.Contains(content => content is FunctionCallContent { Name: CoordinatorArtifactToolName }, retryContents,
                    "修复重试请求应携带首轮的工具调用");
                Assert.Contains(content => content is FunctionResultContent, retryContents,
                    "修复重试请求应携带首轮的工具结果");
                return;
            }
            catch (FriendlyException ex) when (
                ex.Message.Contains("综合报告生成环节异常", StringComparison.Ordinal) && attempt < maxAttempts)
            {
                // barrier 消息丢失的表现（见 AnalyzeAsync_SingleAnalystFails_ShouldDegradeAndReturnReport）→ 记录后重试
                lastFrameworkError = ex;
            }
        }

        Assert.Fail($"重试 {maxAttempts} 次后仍失败: {lastFrameworkError?.Message}");
    }

    private static MarketAnalysisWorkflow CreateWorkflow(
        bool fundamentalFails,
        bool newsEventFails,
        out List<IReadOnlyList<ChatMessage>> coordinatorRequests,
        out List<AnalysisProgressEventArgs> progressEvents,
        out List<string> diagnosticLogs,
        string? coordinatorReply = null,
        Func<List<IReadOnlyList<ChatMessage>>, AIAgent>? createCoordinatorAgent = null)
    {
        coordinatorRequests = [];
        diagnosticLogs = [];
        var capturedProgressEvents = new List<AnalysisProgressEventArgs>();
        progressEvents = capturedProgressEvents;
        var loggerFactory = new CollectingLoggerFactory(diagnosticLogs);

        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(new UserSetting
        {
            // 基本面分析师为必需角色，再显式启用新闻事件分析师，共两位
            EnabledAnalystRoles = new Dictionary<string, bool> { ["NewsEventAnalystAgent"] = true }
        });

        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime()).Returns(new ChatClientRuntime(
            new StubChatClient("unused"),
            "Test",
            "test-model",
            "http://localhost",
            "fingerprint",
            StructuredOutputMode.Text));

        var coordinatorAgent = createCoordinatorAgent?.Invoke(coordinatorRequests) ?? new ChatClientAgent(
            new CoordinatorChatClient(coordinatorRequests, coordinatorReply),
            new ChatClientAgentOptions
            {
                Name = "CoordinatorAnalyst",
                ChatOptions = new ChatOptions()
            });
        var analystFactory = new Mock<IAnalystAgentFactory>();
        analystFactory.Setup(factory => factory.CreateAnalyst(
                It.Is<Type>(type => type.Name == "FundamentalAnalystAgent"),
                It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns((Type _, ChatClientRuntime _, AIContextProvider[]? _, IEnumerable<AITool>? _, Action<Exception>? onAnalysisFailed) =>
                CreateAnalystAgent("FundamentalAnalyst", fundamentalFails, "正常的基本面分析结论", onAnalysisFailed));
        analystFactory.Setup(factory => factory.CreateAnalyst(
                It.Is<Type>(type => type.Name == "NewsEventAnalystAgent"),
                It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns((Type _, ChatClientRuntime _, AIContextProvider[]? _, IEnumerable<AITool>? _, Action<Exception>? onAnalysisFailed) =>
                CreateAnalystAgent("NewsEventAnalyst", newsEventFails, "正常的新闻事件分析结论", onAnalysisFailed));
        analystFactory.Setup(factory => factory.CreateAnalyst(
                It.Is<Type>(type => type.Name == "CoordinatorAnalystAgent"),
                It.IsAny<ChatClientRuntime>(),
                It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                It.IsAny<Action<Exception>?>()))
            .Returns((Type _, ChatClientRuntime _, AIContextProvider[]? _, IEnumerable<AITool>? _, Action<Exception>? _) => coordinatorAgent);

        var marketContext = new MarketContext(settingService.Object, Mock.Of<IServiceProvider>());
        var workflow = new MarketAnalysisWorkflow(
            settingService.Object,
            analystFactory.Object,
            chatClientFactory.Object,
            loggerFactory,
            new AnalysisReportCache(marketContext),
            marketContext,
            new InMemoryArtifactStore(),
            ChainTokenFixtures.CreateMarketService(),
            NullLogger<MarketAnalysisWorkflow>.Instance);

        // 进度事件由降级回调（Executor 线程）与事件循环并发发布，收集端必须自己保证线程安全
        workflow.ProgressChanged += (_, args) =>
        {
            lock (capturedProgressEvents)
            {
                capturedProgressEvents.Add(args);
            }
        };
        return workflow;
    }

    private static AIAgent CreateAnalystAgent(string name, bool fails, string replyText, Action<Exception>? onAnalysisFailed)
    {
        // 与真实 AnalystAgentFactory 行为对齐：传入失败回调的分析师附带失败隔离包装，
        // 内层异常被转换为失败标记消息并触发降级回调
        IChatClient client = fails ? new ThrowingChatClient() : new StubChatClient(replyText);
        return new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions()
        }).WithFailureIsolation(onAnalysisFailed);
    }

    /// <summary>
    /// 与真实协调分析师一致地挂工具并装配工具驱动输出装饰器（闸门）：
    /// 首轮调用工具后给出缺结论字段的 JSON，修复重试轮直接给出合法 JSON、不再调用工具。
    /// </summary>
    private static AIAgent CreateToolUsingCoordinator(List<IReadOnlyList<ChatMessage>> requests)
    {
        var tool = AIFunctionFactory.Create(
            (string analystName) => "分析师产物全文",
            name: CoordinatorArtifactToolName,
            description: "测试用产物读取工具");
        var client = new ScriptedCoordinatorChatClient(requests,
        [
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", CoordinatorArtifactToolName,
                    new Dictionary<string, object?> { ["analystName"] = "FundamentalAnalyst" })
            ])),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"analysis":"我将开始分析","step":1}""")),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, CreateCoordinatorResultJson())),
        ]);

        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Name = "CoordinatorAnalyst",
            ChatOptions = new ChatOptions { Tools = [tool] }
        });
        return agent.WithToolDrivenOutput(client, typeof(CoordinatorResult), StructuredOutputMode.Text, [tool]);
    }

    internal static string CreateCoordinatorResultJson()
    {
        var result = new CoordinatorResult
        {
            OverallScore = 7.5f,
            InvestmentRating = InvestmentRating.Buy,
            TargetPrice = "10-12 元",
            PriceChangeExpectation = "综合判断预计上涨 8-12%",
            TimeHorizon = Duration.MediumTerm,
            TimeHorizonDescription = "中期 6-12 个月",
            RiskLevel = Level.Medium,
            ConfidencePercentage = 70,
            DimensionScores = new AnalysisDimensionScores
            {
                Fundamental = 7,
                Technical = 6,
                Financial = 7,
                Sentiment = 6,
                News = 6
            },
            InvestmentHighlights = ["增长确定性强", "现金流充沛", "估值处于合理区间"],
            RiskFactors = ["行业竞争加剧", "宏观需求波动"],
            OperationSuggestions =
            [
                "建议在 10-10.5 元区间分批建仓",
                "设置 9 元止损位",
                "仓位控制在总资产的 15% 以内"
            ],
            ConsensusAnalysis = "各分析师一致认为该公司基本面保持稳健，主营业务增长逻辑清晰，现金流质量良好，当前估值处于历史偏低区间，适合中长线投资者逢低分批布局。",
            DisagreementAnalysis = "基本面分析师对成长空间更为乐观，而技术分析师提示短期股价存在回调压力，双方对入场时点存在分歧；综合判断为先震荡筑底、后进入趋势行情。",
            Summary = "综合判断建议逢低分批建仓，中期持有",
            KeyIndicators = [.. Enumerable.Range(1, 6).Select(index => new KeyIndicator
            {
                AnalystSource = "技术分析师",
                Category = "技术指标",
                Name = $"指标{index}",
                Value = "买入",
                Signal = "买入",
                Suggestion = "短期关注量能配合情况再做加减仓"
            })],
            QualityMetrics = new AnalysisQualityMetrics
            {
                DataCompletenessPercent = 80,
                AnalystConsensusPercent = 75,
                LimitationsNote = "部分情绪面数据存在延迟，短期剧烈波动期间结论可靠性有所下降",
                OverallQualityLevel = AnalysisQualityLevel.Medium
            }
        };

        var options = new JsonSerializerOptions(JsonSerializerOptions.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };
        return JsonSerializer.Serialize(result, options);
    }

    /// <summary>
    /// 固定回复的 IChatClient 桩。
    /// </summary>
    private sealed class StubChatClient(string replyText) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, replyText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// 收集日志文本的 ILoggerFactory，用于测试失败时输出工作流诊断。
    /// </summary>
    private sealed class CollectingLoggerFactory(List<string> sink) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(sink, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class CollectingLogger(List<string> sink, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var text = $"[{categoryName}] {formatter(state, exception)}";
            lock (sink)
            {
                sink.Add(text);
            }
        }
    }

    /// <summary>
    /// 模拟分析师运行故障的 IChatClient 桩。
    /// </summary>
    private sealed class ThrowingChatClient : IChatClient
    {
        public const string FailureReason = "模拟的分析师运行故障";

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(FailureReason);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(FailureReason);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// 记录请求并返回指定回复（默认为合法 CoordinatorResult JSON）的 IChatClient 桩。
    /// </summary>
    private sealed class CoordinatorChatClient(List<IReadOnlyList<ChatMessage>> requests, string? replyText = null) : IChatClient
    {
        private readonly string _replyJson = replyText ?? CreateCoordinatorResultJson();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            requests.Add([.. messages]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _replyJson)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            requests.Add([.. messages]);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, _replyJson);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// 按脚本顺序回复并记录每次请求的协调分析师 IChatClient 桩。
    /// 协调器经 RunAsync 非流式调用，因此不提供流式实现。
    /// </summary>
    private sealed class ScriptedCoordinatorChatClient(
        List<IReadOnlyList<ChatMessage>> requests,
        IReadOnlyList<Func<ChatResponse>> script) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            requests.Add([.. messages]);
            return Task.FromResult(script[requests.Count - 1]());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("协调分析师经 RunAsync 非流式调用");

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
