using System.Net;
using System.Runtime.CompilerServices;
using System.Web;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.TokenManagement;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders.Polymarket;
using MarketAssistant.Infrastructure.AdaptiveCards;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Prediction;
using MarketAssistant.Services;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

[TestClass]
[TestCategory("Unit")]
public sealed class PredictionMarketsPageViewModelTest
{
    private const string ConditionId = "0xfd0fb47daa40f79ed1bd8a0645d028c4583391b70860e4447f93b3b9fe797865";
    private const string TokenId = "45053521911672808043600263178798111402897730682087979734684574823004307023433";

    private const string EventsJson = """
        [{
          "id": "770451", "slug": "fed-decision", "title": "Fed Decision in January?",
          "active": true, "closed": false, "volume24hr": 12345.6, "liquidity": 89012.3,
          "endDate": "2027-01-28T04:59:00Z", "markets": []
        }]
        """;

    private const string EventJson = $$"""
        [{
          "id": "770451", "slug": "fed-decision", "title": "Fed Decision in January?",
          "description": "Event rules", "resolutionSource": "https://example.com",
          "active": true, "closed": false, "markets": [{
            "id": "3215010", "question": "Will the Fed cut rates?", "conditionId": "{{ConditionId}}",
            "groupItemTitle": "Cut", "active": true, "closed": false, "acceptingOrders": true,
            "bestBid": "0.006", "bestAsk": "0.007", "volumeNum": "12345.6", "liquidityNum": "6789.1",
            "outcomes": "[\"Yes\", \"No\"]",
            "outcomePrices": "[\"0.0065\", \"0.9935\"]",
            "clobTokenIds": "[\"{{TokenId}}\", \"54892629532396715672060844552184409083592827625930470370999146720346626910259\"]"
          }]
        }]
        """;

    [TestMethod]
    public async Task SearchEvents_PopulatesEventRows()
    {
        var (client, _) = CreateClient(request =>
            request.RequestUri!.AbsolutePath.StartsWith("/tags/", StringComparison.Ordinal)
                ? StubHttpHandler.Json("""{"id":"1","label":"Sports","slug":"sports"}""")
                : StubHttpHandler.Json(EventsJson));
        var (page, _) = CreatePage(client);

        await page.SearchEventsCommand.ExecuteAsync(null);

        var row = Assert.ContainsSingle(page.Events);
        Assert.AreEqual("770451", row.Event.Id);
        Assert.AreEqual("Fed Decision in January?", row.Title);
        Assert.Contains("12,345.60", row.VolumeText);
        Assert.AreEqual(LoadState.Ready, page.State);
    }

    [TestMethod]
    public async Task Categories_LoadPlatformTagsAndSelectionFiltersEvents()
    {
        var (client, requests) = CreateClient(Responder);
        var (page, _) = CreatePage(client);
        Assert.IsTrue(await TestWait.WaitUntilAsync(() => page.Categories.Count == 9 && page.State == LoadState.Ready, TimeSpan.FromSeconds(2)), "等待条件超时未成立");

        Assert.AreEqual("全部", page.Categories[0].Label);
        Assert.IsTrue(page.Categories[0].IsSelected);
        var crypto = page.Categories.Single(row => row.Slug == "crypto");

        await page.SelectCategoryCommand.ExecuteAsync(crypto);

        Assert.IsTrue(crypto.IsSelected);
        Assert.IsFalse(page.Categories[0].IsSelected);
        var lastEventsRequest = requests.Last(url => new Uri(url).AbsolutePath == "/events");
        Assert.AreEqual("crypto", HttpUtility.ParseQueryString(new Uri(lastEventsRequest).Query)["tag_slug"]);
    }

    [TestMethod]
    public async Task OpenEvent_ExcludesClosedMarkets()
    {
        const string detailJson = """
            [{
              "id": "770451", "slug": "fed-decision", "title": "Fed Decision",
              "active": true, "closed": false,
              "markets": [
                {
                  "id": "1", "question": "Open market", "conditionId": "0xopen",
                  "closed": false, "acceptingOrders": true,
                  "outcomes": "[\"Yes\", \"No\"]", "outcomePrices": "[\"0.5\", \"0.5\"]",
                  "clobTokenIds": "[\"open-yes\", \"open-no\"]"
                },
                {
                  "id": "2", "question": "Closed market", "conditionId": "0xclosed",
                  "closed": true, "acceptingOrders": false,
                  "outcomes": "[\"Yes\", \"No\"]", "outcomePrices": "[\"1\", \"0\"]",
                  "clobTokenIds": "[\"closed-yes\", \"closed-no\"]"
                }
              ]
            }]
            """;
        var (client, _) = CreateClient(request =>
            request.RequestUri!.AbsolutePath == "/events"
            && HttpUtility.ParseQueryString(request.RequestUri.Query)["slug"] is not null
                ? StubHttpHandler.Json(detailJson)
                : Responder(request));
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());

        var market = Assert.ContainsSingle(page.Detail.Markets);
        Assert.AreEqual("Open market", market.Question);
        Assert.IsFalse(market.Market.Closed);
    }

    [TestMethod]
    public async Task OpenEvent_LoadsMarketOutcomeBookHistoryAndResolution()
    {
        var (client, _) = CreateClient(Responder);
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());

        var detail = page.Detail;
        Assert.AreEqual("Fed Decision in January?", detail.Event?.Title);
        var market = Assert.ContainsSingle(detail.Markets);
        Assert.AreEqual("Cut", market.GroupTitle);
        Assert.HasCount(2, detail.Outcomes);
        Assert.AreEqual("Yes", detail.SelectedOutcome?.Name);
        Assert.AreEqual("0.65%", detail.SelectedOutcome?.ProbabilityText);
        Assert.IsNotNull(detail.OrderBook);
        Assert.HasCount(2, detail.History!.Points);
        Assert.AreEqual("resolved", detail.Resolution?.Status);
        Assert.Contains("已结算", detail.ResolutionText);
        Assert.Contains("Yes 1 USDC/份", detail.PayoutText);
        Assert.IsTrue(detail.HasDetailContent);
    }

    [TestMethod]
    public async Task OpenEventTwice_DoesNotThrowAfterFirstLoad()
    {
        var (client, _) = CreateClient(Responder);
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());
        await page.OpenEventCommand.ExecuteAsync(EventRow());

        Assert.AreEqual("Fed Decision in January?", page.Detail.Event?.Title);
        Assert.IsNotNull(page.Detail.OrderBook);
        Assert.AreEqual(LoadState.Ready, page.Detail.State);
    }

    [TestMethod]
    public async Task OpenEvent_DoesNotDuplicateInitialResolutionOrHistoryRequests()
    {
        var (client, requests) = CreateClient(Responder);
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());

        Assert.AreEqual(1, requests.Count(url => new Uri(url).AbsolutePath == "/v2/resolutions"));
        Assert.AreEqual(1, requests.Count(url => new Uri(url).AbsolutePath == "/v2/prices-history"));
        Assert.AreEqual(1, requests.Count(url => new Uri(url).AbsolutePath == "/book"));
    }

    [TestMethod]
    public async Task BookFailure_DoesNotHideSuccessfullyLoadedHistory()
    {
        var (client, _) = CreateClient(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/book")
                return StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError);
            return Responder(request);
        });
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());

        var detail = page.Detail;
        Assert.IsNull(detail.OrderBook);
        Assert.IsNotEmpty(detail.OrderBookError);
        Assert.IsNotNull(detail.History);
        Assert.IsEmpty(detail.HistoryError);
        Assert.IsTrue(detail.HasHistory);
    }

    [TestMethod]
    public async Task HistoryFailure_DoesNotHideSuccessfullyLoadedBook()
    {
        var (client, _) = CreateClient(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/prices-history")
                return StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError);
            return Responder(request);
        });
        var (page, _) = CreatePage(client);

        await page.OpenEventCommand.ExecuteAsync(EventRow());

        var detail = page.Detail;
        Assert.IsNotNull(detail.OrderBook);
        Assert.IsEmpty(detail.OrderBookError);
        Assert.IsNull(detail.History);
        Assert.IsNotEmpty(detail.HistoryError);
    }

    [TestMethod]
    public async Task SelectOutcome_ReloadsBookAndHistoryForThatToken()
    {
        var (client, requests) = CreateClient(Responder);
        var (page, _) = CreatePage(client);
        await page.OpenEventCommand.ExecuteAsync(EventRow());
        var secondOutcome = page.Detail.Outcomes[1];

        await page.Detail.SelectOutcomeCommand.ExecuteAsync(secondOutcome);

        Assert.AreEqual("No", page.Detail.SelectedOutcome?.Name);
        var historyUri = requests
            .Select(url => new Uri(url))
            .Where(uri => uri.AbsolutePath == "/v2/prices-history")
            .Last();
        Assert.AreEqual(secondOutcome.OutcomeId, HttpUtility.ParseQueryString(historyUri.Query)["token_id"]);
        Assert.AreEqual(2, requests.Count(url => new Uri(url).AbsolutePath == "/v2/prices-history"));
        Assert.AreEqual(2, requests.Count(url => new Uri(url).AbsolutePath == "/book"));
    }

    [TestMethod]
    public async Task SelectOutcome_WhenEarlierBookArrivesLate_DoesNotOverwriteCurrentOutcome()
    {
        var firstBook = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var responder = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsolutePath == "/book" &&
                HttpUtility.ParseQueryString(request.RequestUri.Query)["token_id"] == TokenId)
                return await firstBook.Task.WaitAsync(cancellationToken);
            return Responder(request);
        });
        var (client, _) = CreateClient(responder);
        var (page, _) = CreatePage(client);
        var openTask = page.OpenEventCommand.ExecuteAsync(EventRow());
        Assert.IsTrue(await TestWait.WaitUntilAsync(() => page.Detail.Outcomes.Count == 2, TimeSpan.FromSeconds(2)), "等待条件超时未成立");

        await page.Detail.SelectOutcomeCommand.ExecuteAsync(page.Detail.Outcomes[1]);
        var secondBook = page.Detail.OrderBook;
        Assert.IsNotNull(secondBook);
        Assert.AreNotEqual(TokenId, secondBook.OutcomeId);

        firstBook.SetResult(StubHttpHandler.Json($$"""
            {"market":"{{ConditionId}}","asset_id":"{{TokenId}}","timestamp":"1797275536089",
             "bids":[{"price":"0.001","size":"1"}],"asks":[{"price":"0.999","size":"1"}],
             "tick_size":"0.001","min_order_size":"5","last_trade_price":"0.0065"}
            """));
        await openTask;
        await Task.Delay(50);

        Assert.AreEqual(secondBook, page.Detail.OrderBook);
    }

    [TestMethod]
    public async Task AnalyzeOutcome_PopulatesStructuredResult()
    {
        var createdTypes = new List<Type>();
        IReadOnlyList<AIContextProvider> contextProviders = [];
        var service = CreateAnalysisService(
            ValidAnalysisJson,
            (type, providers) =>
            {
                createdTypes.Add(type);
                contextProviders = providers;
            });
        var (client, _) = CreateClient(Responder);
        var (page, _) = CreatePage(client, service);
        await page.OpenEventCommand.ExecuteAsync(EventRow());

        await page.Detail.AnalyzeOutcomeCommand.ExecuteAsync(null);

        var detail = page.Detail;
        Assert.IsTrue(detail.HasAnalysisResult);
        Assert.IsEmpty(detail.AnalysisError);
        Assert.IsFalse(detail.IsAnalysisLoading);
        Assert.AreEqual("市场低估", detail.AnalysisVerdictText);
        Assert.AreEqual("65%", detail.AnalysisMarketProbabilityText);
        Assert.AreEqual("72%", detail.AnalysisFairProbabilityText);
        Assert.Contains("+7", detail.AnalysisEdgeText);
        Assert.Contains("68%", detail.AnalysisConfidenceText);
        Assert.HasCount(2, detail.AnalysisKeyDrivers);
        Assert.HasCount(1, detail.AnalysisRisks);
        Assert.IsFalse(detail.HasAnalysisDataGaps);
        Assert.AreEqual(typeof(PredictionAnalystAgent), Assert.ContainsSingle(createdTypes));
        Assert.IsNotEmpty(contextProviders);
    }

    [TestMethod]
    public async Task AnalyzeOutcome_Failure_ShowsErrorWithoutResult()
    {
        var service = CreateAnalysisService(ValidAnalysisJson, createFailure: new FriendlyException("模型暂不可用"));
        var (client, _) = CreateClient(Responder);
        var (page, _) = CreatePage(client, service);
        await page.OpenEventCommand.ExecuteAsync(EventRow());

        await page.Detail.AnalyzeOutcomeCommand.ExecuteAsync(null);

        var detail = page.Detail;
        Assert.IsFalse(detail.HasAnalysisResult);
        Assert.IsNull(detail.AnalysisResult);
        Assert.IsTrue(detail.HasAnalysisError);
        Assert.Contains("模型暂不可用", detail.AnalysisError);
        Assert.IsFalse(detail.IsAnalysisLoading);
    }

    [TestMethod]
    public async Task SelectOutcome_ClearsPreviousAnalysis()
    {
        var (client, _) = CreateClient(Responder);
        var (page, _) = CreatePage(client);
        await page.OpenEventCommand.ExecuteAsync(EventRow());
        await page.Detail.AnalyzeOutcomeCommand.ExecuteAsync(null);
        Assert.IsTrue(page.Detail.HasAnalysisResult);

        await page.Detail.SelectOutcomeCommand.ExecuteAsync(page.Detail.Outcomes[1]);

        Assert.IsFalse(page.Detail.HasAnalysisResult);
        Assert.IsNull(page.Detail.AnalysisResult);
        Assert.IsEmpty(page.Detail.AnalysisError);
    }

    [TestMethod]
    public async Task AnalyzeOutcome_RecordsTheDecisionAsPending()
    {
        var (client, _) = CreateClient(Responder);
        var (page, records) = CreatePage(client);
        await page.OpenEventCommand.ExecuteAsync(EventRow());

        await page.Detail.AnalyzeOutcomeCommand.ExecuteAsync(null);

        var summary = await records.GetSummaryAsync(DateTimeOffset.UtcNow);
        Assert.AreEqual(1, summary.Total);
        Assert.AreEqual(1, summary.Pending, "刚记录的判断尚未结算，也不应立刻去核对");
    }

    [TestMethod]
    public async Task ScanEvent_RecordsEachMarket_AndResolutionIsScoredUnderEventScan()
    {
        const string scanJson = $$"""
            {
              "subject": "Fed Decision in January?",
              "markets": [{
                "marketId": "{{ConditionId}}",
                "question": "Will the Fed cut rates?",
                "marketImpliedProbability": 0.0065,
                "estimatedFairProbability": 0.02,
                "edge": 0.0135,
                "verdict": "Undervalued",
                "confidencePercentage": 55,
                "note": "长尾市场定价偏低，但流动性有限，只作观察。"
              }],
              "summary": "事件内只有一个市场，不存在自洽性问题。"
            }
            """;
        var (client, _) = CreateClient(Responder);
        var (page, records) = CreatePage(client, CreateAnalysisService(scanJson));
        await page.OpenEventCommand.ExecuteAsync(EventRow());

        await page.Detail.ScanEventCommand.ExecuteAsync(null);
        var summary = await records.GetSummaryAsync(
            DateTimeOffset.UtcNow + PredictionRecordStatistics.RecheckInterval + TimeSpan.FromMinutes(1));

        Assert.IsTrue(page.Detail.HasScanResult);
        Assert.AreEqual(0, summary.Pending, "到期核对后，已结算的扫描记录不再待核对");
        Assert.AreEqual(0, summary.OutcomeAnalysis.Resolved, "扫描记录只计入事件扫描，不混入单 outcome 分析");
        Assert.AreEqual(1, summary.EventScan.Resolved);
        Assert.AreEqual(1, summary.EventScan.Scored);
        Assert.AreEqual(1, summary.EventScan.Hits, "结论为低估，结算结果 Yes 获胜，方向命中");
    }

    [TestMethod]
    public async Task Reload_KeepsTheCurrentRowsUntilNewDataArrive()
    {
        var delayedSearch = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCount = 0;
        var (client, _) = CreateClient((request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsolutePath == "/events" && ++searchCount > 1)
                return delayedSearch.Task.WaitAsync(cancellationToken);
            return Task.FromResult(Responder(request));
        });
        var (page, _) = CreatePage(client);
        Assert.IsTrue(await TestWait.WaitUntilAsync(() => page.Events.Count == 1 && page.State == LoadState.Ready, TimeSpan.FromSeconds(2)), "等待条件超时未成立");

        var reload = page.SearchEventsCommand.ExecuteAsync(null);
        Assert.IsTrue(page.IsLoading);
        Assert.AreEqual(1, page.Events.Count, "刷新期间保留原有内容，列表不会先清空");
        Assert.IsFalse(page.IsInitialLoading, "已有内容时的刷新不再显示加载点");

        delayedSearch.SetResult(StubHttpHandler.Json("""
            [{"id": "2", "slug": "other", "title": "Other event", "active": true, "closed": false, "markets": []}]
            """));
        await reload;

        Assert.AreEqual("Other event", Assert.ContainsSingle(page.Events).Title);
    }

    private static PredictionEventRow EventRow() =>
        new(new PredictionEventSummary
        {
            Id = "770451",
            Slug = "fed-decision",
            Title = "Fed"
        });

    private static (PredictionMarketsPageViewModel Page, PredictionRecordService Records) CreatePage(
        PolymarketClient client,
        PredictionAnalysisService? analysisService = null)
    {
        var records = new PredictionRecordService(
            NullLogger<PredictionRecordService>.Instance,
            client,
            Path.Combine(Path.GetTempPath(), $"prediction-records-{Guid.NewGuid():N}.db"));
        var page = new PredictionMarketsPageViewModel(
            client,
            analysisService ?? CreateAnalysisService(ValidAnalysisJson),
            records,
            CreateChatSidebar(),
            NullLogger<PredictionMarketsPageViewModel>.Instance,
            NullLogger<PredictionEventDetailViewModel>.Instance);
        return (page, records);
    }

    private const string ValidAnalysisJson = """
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

    private static PredictionAnalysisService CreateAnalysisService(
        string replyText,
        Action<Type, IReadOnlyList<AIContextProvider>>? onAgentCreated = null,
        Exception? createFailure = null)
    {
        var agentFactory = new Mock<IAnalystAgentFactory>();
        if (createFailure is not null)
        {
            agentFactory.Setup(factory => factory.CreateAnalyst(
                    It.IsAny<Type>(), It.IsAny<ChatClientRuntime>(),
                    It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                    It.IsAny<Action<Exception>?>()))
                .Throws(createFailure);
        }
        else
        {
            agentFactory.Setup(factory => factory.CreateAnalyst(
                    It.IsAny<Type>(), It.IsAny<ChatClientRuntime>(),
                    It.IsAny<AIContextProvider[]?>(), It.IsAny<IEnumerable<AITool>?>(),
                    It.IsAny<Action<Exception>?>()))
                .Returns((Type type, ChatClientRuntime _, AIContextProvider[]? providers, IEnumerable<AITool>? _, Action<Exception>? _) =>
                {
                    onAgentCreated?.Invoke(type, providers ?? []);
                    return new ChatClientAgent(
                        new StubChatClient(replyText),
                        new ChatClientAgentOptions { Name = "PredictionAnalyst" });
                });
        }

        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory.Setup(factory => factory.CreateRuntime(It.IsAny<string?>()))
            .Returns(new ChatClientRuntime(
                new StubChatClient("unused"),
                "Test",
                "test-model",
                "http://localhost",
                "fingerprint",
                StructuredOutputMode.JsonObject));

        var userSettingService = new Mock<IUserSettingService>();
        userSettingService.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());
        return new PredictionAnalysisService(
            agentFactory.Object,
            chatClientFactory.Object,
            new TokenUsageRecorder(),
            userSettingService.Object,
            NullLogger<PredictionAnalysisService>.Instance);
    }

    private static ChatSidebarViewModel CreateChatSidebar()
    {
        var persistence = new ChatSessionPersistenceService(
            NullLogger<ChatSessionPersistenceService>.Instance,
            Path.Combine(Path.GetTempPath(), $"prediction-chat-{Guid.NewGuid():N}.db"));
        return new ChatSidebarViewModel(
            NullLogger<ChatSidebarViewModel>.Instance,
            Mock.Of<IMarketChatSessionFactory>(),
            persistence,
            Mock.Of<IDialogService>(),
            new AdaptiveCardConverter([], NullLogger<AdaptiveCardConverter>.Instance));
    }

    private sealed class StubChatClient(string replyText) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText)));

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

    private static (PolymarketClient Client, List<string> Requests) CreateClient(
        Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        CreateClient((request, _) => Task.FromResult(responder(request)));

    private static (PolymarketClient Client, List<string> Requests) CreateClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var requests = new List<string>();
        var handler = new StubHttpHandler((request, cancellationToken) =>
        {
            requests.Add(request.RequestUri!.ToString());
            return responder(request, cancellationToken);
        });
        var factory = handler.CreateFactory(name => new Uri(name switch
        {
            PolymarketClient.GammaClientName => "https://gamma-api.polymarket.com",
            PolymarketClient.ClobClientName => "https://clob.polymarket.com",
            PolymarketClient.DataClientName => "https://data-api.polymarket.com",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        }));
        return (new PolymarketClient(factory), requests);
    }

    private static HttpResponseMessage Responder(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.StartsWith("/tags/", StringComparison.Ordinal))
        {
            var id = path["/tags/".Length..];
            return StubHttpHandler.Json(id switch
            {
                "1" => """{"id":"1","label":"Sports","slug":"sports"}""",
                "2" => """{"id":"2","label":"Politics","slug":"politics"}""",
                "3" => """{"id":"3","label":"Election","slug":"election"}""",
                "21" => """{"id":"21","label":"Crypto","slug":"crypto"}""",
                "120" => """{"id":"120","label":"Finance","slug":"finance"}""",
                "596" => """{"id":"596","label":"Culture","slug":"culture"}""",
                "1401" => """{"id":"1401","label":"Tech","slug":"tech"}""",
                "100265" => """{"id":"100265","label":"Geopolitics","slug":"geopolitics"}""",
                _ => $$"""{"id":"{{id}}","label":"Tag {{id}}","slug":"tag-{{id}}"}"""
            });
        }

        return path switch
        {
            "/events" => StubHttpHandler.Json(EventJson),
            "/book" => StubHttpHandler.Json($$"""
                {"market":"{{ConditionId}}","asset_id":"{{HttpUtility.ParseQueryString(request.RequestUri.Query)["token_id"]}}","timestamp":"1797275536089",
                 "bids":[{"price":"0.006","size":"200"}],"asks":[{"price":"0.007","size":"500"}],
                 "tick_size":"0.001","min_order_size":"5","last_trade_price":"0.0065"}
                """),
            "/v2/prices-history" => StubHttpHandler.Json("""
                {"data":[{"timestamp":1796673600,"price":0.0095,"resolution_seconds":3600},
                         {"timestamp":1796677200,"price":0.008,"resolution_seconds":3600}],
                 "pagination":{"has_more":false,"next_cursor":null}}
                """),
            "/v2/resolutions" => StubHttpHandler.Json($$"""
                {"data":[{"condition_id":"{{ConditionId}}","status":"resolved","payouts":[1000000,0],
                          "resolved_at":"2026-12-14T12:34:56Z","was_disputed":false}]}
                """),
            _ => StubHttpHandler.Json("{}", HttpStatusCode.NotFound)
        };
    }
}
