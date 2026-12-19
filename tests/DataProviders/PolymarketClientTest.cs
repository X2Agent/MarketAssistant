using System.Net;
using System.Web;
using MarketAssistant.DataProviders.Polymarket;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Prediction;

namespace TestMarketAssistant.DataProviders;

[TestClass]
[TestCategory("Unit")]
public sealed class PolymarketClientTest
{
    private const string TokenId = "45053521911672808043600263178798111402897730682087979734684574823004307023433";
    private const string ConditionId = "0xfd0fb47daa40f79ed1bd8a0645d028c4583391b70860e4447f93b3b9fe797865";

    private const string EventJson = """
        [
          {
            "id": "770451",
            "slug": "fed-decision-in-january",
            "title": "Fed Decision in January?",
            "description": "Will the Fed change rates in January?",
            "resolutionSource": "https://www.federalreserve.gov/",
            "endDate": "2027-01-28T04:59:00Z",
            "active": true,
            "closed": false,
            "volume24hr": 12345.67,
            "liquidity": 89012.34,
            "volume": 567890.12,
            "openInterest": 34567.89,
            "tags": [{ "id": "1", "label": "Fed", "slug": "fed" }],
            "markets": [
              {
                "id": "3215010",
                "question": "Will the Fed cut rates in January?",
                "slug": "will-the-fed-cut-rates-in-january",
                "conditionId": "0xfd0fb47daa40f79ed1bd8a0645d028c4583391b70860e4447f93b3b9fe797865",
                "description": "Resolves Yes if the Fed cuts rates.",
                "groupItemTitle": "Cut",
                "endDate": "2027-01-28T04:59:00Z",
                "active": true,
                "closed": false,
                "acceptingOrders": true,
                "enableOrderBook": true,
                "negRisk": true,
                "orderPriceMinTickSize": 0.001,
                "orderMinSize": 5,
                "bestBid": 0.006,
                "bestAsk": 0.007,
                "spread": 0.001,
                "lastTradePrice": 0.0065,
                "volumeNum": 12345.6,
                "liquidityNum": 6789.1,
                "outcomes": "[\"Yes\", \"No\"]",
                "outcomePrices": "[\"0.0065\", \"0.9935\"]",
                "clobTokenIds": "[\"45053521911672808043600263178798111402897730682087979734684574823004307023433\", \"54892629532396715672060844552184409083592827625930470370999146720346626910259\"]"
              }
            ]
          }
        ]
        """;

    private const string BookJson = """
        {
          "market": "0xfd0fb47daa40f79ed1bd8a0645d028c4583391b70860e4447f93b3b9fe797865",
          "asset_id": "45053521911672808043600263178798111402897730682087979734684574823004307023433",
          "timestamp": "1797275536089",
          "bids": [
            { "price": "0.004", "size": "100" },
            { "price": "0.006", "size": "200" },
            { "price": "0.005", "size": "300" }
          ],
          "asks": [
            { "price": "0.009", "size": "400" },
            { "price": "0.007", "size": "500" },
            { "price": "0.008", "size": "600" }
          ],
          "min_order_size": "5",
          "tick_size": "0.001",
          "neg_risk": true,
          "last_trade_price": "0.0065"
        }
        """;

    private static readonly PredictionOutcomeRef Outcome =
        new(ConditionId, TokenId, 0);

    private static (PolymarketClient Client, StubHttpHandler Handler) CreateClient(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpHandler(responder);
        var factory = handler.CreateFactory(name => new Uri(name switch
        {
            PolymarketClient.GammaClientName => "https://gamma-api.polymarket.com",
            PolymarketClient.ClobClientName => "https://clob.polymarket.com",
            PolymarketClient.DataClientName => "https://data-api.polymarket.com",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        }));
        return (new PolymarketClient(factory), handler);
    }

    private static string Query(HttpRequestMessage request, string key) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)[key] ?? string.Empty;

    [TestMethod]
    public async Task GetEventAsync_MapsStringifiedArraysAndKeepsOutcomeIdAsString()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(EventJson));

        var result = await client.GetEventAsync("770451");

        var response = result.Data;
        Assert.IsNotNull(response);
        Assert.AreEqual("770451", response.Id);
        Assert.AreEqual("Fed Decision in January?", response.Title);
        Assert.AreEqual(1, response.Markets.Count);
        Assert.AreEqual("Fed", Assert.ContainsSingle(response.Tags).Label);
        var market = Assert.ContainsSingle(response.Markets);
        Assert.AreEqual(ConditionId, market.MarketId);
        Assert.AreEqual(0.006m, market.BestBid);
        Assert.IsTrue(market.AcceptingOrders);
        Assert.AreEqual(2, market.Outcomes.Count);
        Assert.AreEqual("Yes", market.Outcomes[0].Name);
        Assert.AreEqual(0, market.Outcomes[0].Index);
        Assert.AreEqual(0.0065m, market.Outcomes[0].Price);
        Assert.AreEqual(TokenId, market.Outcomes[0].OutcomeId);
        Assert.AreEqual("54892629532396715672060844552184409083592827625930470370999146720346626910259", market.Outcomes[1].OutcomeId);
        Assert.AreEqual("770451", Query(new HttpRequestMessage(HttpMethod.Get, handler.RequestUrls.Single()), "id"));
    }

    [TestMethod]
    public async Task GetEventAsync_SlugUsesSlugQuery()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(EventJson));

        await client.GetEventAsync("fed-decision-in-january");

        var uri = new Uri(handler.RequestUrls.Single());
        var query = HttpUtility.ParseQueryString(uri.Query);
        Assert.AreEqual("fed-decision-in-january", query["slug"]);
        Assert.IsNull(query["id"]);
    }

    [TestMethod]
    public async Task SearchEventsAsync_KeywordUsesPublicSearchAndReturnsSummariesOnly()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json($$"""{"events":{{EventJson}}}"""));

        var result = await client.SearchEventsAsync("fed", categorySlug: null, includeClosed: false, limit: 5);

        var events = result.Data;
        var summary = Assert.ContainsSingle(events);
        Assert.AreEqual("770451", summary.Id);
        Assert.AreEqual(1, summary.MarketCount);
        Assert.AreEqual(12345.67m, summary.Volume24Hours);
        var uri = new Uri(handler.RequestUrls.Single());
        Assert.AreEqual("/public-search", uri.AbsolutePath);
        Assert.AreEqual("fed", HttpUtility.ParseQueryString(uri.Query)["q"]);
        Assert.AreEqual("5", HttpUtility.ParseQueryString(uri.Query)["limit_per_page"]);
    }

    [TestMethod]
    public async Task SearchEventsAsync_KeywordLimitAppliesToTotalEventsNotOnlyPerSearchCategory()
    {
        const string json = """
            {"events":[
              {"id":"1","title":"First","markets":[]},
              {"id":"2","title":"Second","markets":[]}
            ]}
            """;
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(json));

        var result = await client.SearchEventsAsync("fed", categorySlug: null, includeClosed: false, limit: 1);

        Assert.AreEqual("1", Assert.ContainsSingle(result.Data).Id);
    }

    [TestMethod]
    public async Task SearchEventsAsync_WithoutKeywordUsesEventsEndpoint()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(EventJson));

        await client.SearchEventsAsync(null, categorySlug: null, includeClosed: false, limit: 3);

        var uri = new Uri(handler.RequestUrls.Single());
        var query = HttpUtility.ParseQueryString(uri.Query);
        Assert.AreEqual("/events", uri.AbsolutePath);
        Assert.AreEqual("3", query["limit"]);
        Assert.AreEqual("true", query["active"]);
        Assert.AreEqual("false", query["closed"]);
        Assert.AreEqual("volume24hr", query["order"]);
        Assert.AreEqual("false", query["ascending"]);
        Assert.IsNull(query["tag_slug"]);
    }

    [TestMethod]
    public async Task SearchEventsAsync_IncludingClosed_DoesNotFilterToActiveOnly()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json("[]"));

        await client.SearchEventsAsync(null, categorySlug: null, includeClosed: true, limit: 3);

        var query = HttpUtility.ParseQueryString(new Uri(handler.RequestUrls.Single()).Query);
        Assert.IsNull(query["active"]);
        Assert.IsNull(query["closed"]);
    }

    [TestMethod]
    public async Task SearchEventsAsync_ExcludesClosedAndAllClosedEventsBeforeTakingLimit()
    {
        const string json = """
            [
              {"id":"1","slug":"settled","title":"Settled","closed":true,"markets":[{"question":"q","closed":true}]},
              {"id":"2","slug":"all-closed","title":"All closed","closed":false,"markets":[{"question":"q","closed":true},{"question":"q2","closed":true}]},
              {"id":"3","slug":"open","title":"Open","closed":false,"markets":[{"question":"q","closed":false}]}
            ]
            """;
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(json));

        var result = await client.SearchEventsAsync(null, categorySlug: null, includeClosed: false, limit: 1);

        Assert.AreEqual("3", Assert.ContainsSingle(result.Data).Id);
    }

    [TestMethod]
    public async Task SearchEventsAsync_KeywordExcludesClosedEventsEvenWhenServerReturnsThem()
    {
        const string json = """
            {"events":[
              {"id":"1","title":"Closed","closed":true,"markets":[]},
              {"id":"2","title":"Open","closed":false,"markets":[]}
            ]}
            """;
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(json));

        var result = await client.SearchEventsAsync("fed", categorySlug: null, includeClosed: false, limit: 5);

        Assert.AreEqual("2", Assert.ContainsSingle(result.Data).Id);
    }

    [TestMethod]
    public async Task SearchEventsAsync_WithCategoryForwardsTagAndKeepsOnlyMatchingTaggedEvents()
    {
        const string json = """
            [
              {"id":"1","slug":"crypto","title":"Crypto","closed":false,"tags":[{"id":"1","label":"Crypto","slug":"crypto"}],"markets":[]},
              {"id":"2","slug":"sports","title":"Sports","closed":false,"tags":[{"id":"2","label":"Sports","slug":"sports"}],"markets":[]}
            ]
            """;
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(json));

        var result = await client.SearchEventsAsync(null, categorySlug: "crypto", includeClosed: false, limit: 5);

        Assert.AreEqual("1", Assert.ContainsSingle(result.Data).Id);
        var query = HttpUtility.ParseQueryString(new Uri(handler.RequestUrls.Single()).Query);
        Assert.AreEqual("crypto", query["tag_slug"]);
    }

    [TestMethod]
    public async Task SearchEventsAsync_KeywordWithCategoryForwardsEventsTag()
    {
        const string json = """
            {"events":[
              {"id":"1","title":"Crypto","closed":false,"tags":[{"id":"1","label":"Crypto","slug":"crypto"}],"markets":[]},
              {"id":"2","title":"Other","closed":false,"tags":[{"id":"2","label":"Sports","slug":"sports"}],"markets":[]}
            ]}
            """;
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(json));

        var result = await client.SearchEventsAsync("fed", categorySlug: "crypto", includeClosed: false, limit: 5);

        Assert.AreEqual("1", Assert.ContainsSingle(result.Data).Id);
        var uri = new Uri(handler.RequestUrls.Single());
        Assert.AreEqual("/public-search", uri.AbsolutePath);
        Assert.AreEqual("crypto", HttpUtility.ParseQueryString(uri.Query)["events_tag"]);
    }

    [TestMethod]
    public async Task GetCategoriesAsync_FetchesRootCategoryTagsFromPlatformTagEndpoint()
    {
        var (client, handler) = CreateClient(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var id = path.StartsWith("/tags/", StringComparison.Ordinal) ? path["/tags/".Length..] : string.Empty;
            return StubHttpHandler.Json(id switch
            {
                "1" => """{"id":"1","label":"Sports","slug":"sports"}""",
                "2" => """{"id":"2","label":"Politics","slug":"politics"}""",
                "3" => """{"id":"3","label":"Election","slug":"election"}""",
                "21" => """{"id":"21","label":"Crypto","slug":"crypto"}""",
                "120" => """{"id":"120","label":"Finance","slug":"finance"}""",
                "596" => """{"id":"596","label":"Culture","slug":"culture","forceHide":true}""",
                "1401" => """{"id":"1401","label":"Tech","slug":"tech"}""",
                "100265" => """{"id":"100265","label":"Geopolitics","slug":"geopolitics"}""",
                _ => "{}"
            });
        });

        var result = await client.GetCategoriesAsync();

        Assert.HasCount(7, result.Data);
        Assert.AreEqual("sports", result.Data[0].Slug);
        Assert.AreEqual("politics", result.Data[1].Slug);
        Assert.AreEqual("crypto", result.Data[3].Slug);
        Assert.AreEqual("geopolitics", result.Data[^1].Slug);
        Assert.IsFalse(result.Data.Any(tag => tag.Slug == "culture"));
        CollectionAssert.AreEquivalent(
            new[] { "1", "2", "3", "21", "120", "596", "1401", "100265" },
            handler.RequestUrls.Select(url => new Uri(url).AbsolutePath["/tags/".Length..]).ToArray());
    }

    [TestMethod]
    public async Task GetOrderBookAsync_SortsSidesAndCalculatesBestPricesAndSpread()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(BookJson));

        var result = await client.GetOrderBookAsync(Outcome, depth: 2);

        var book = result.Data;
        Assert.IsNotNull(book);
        Assert.AreEqual(ConditionId, book.MarketId);
        Assert.AreEqual(TokenId, book.OutcomeId);
        Assert.AreEqual(0, book.OutcomeIndex);
        Assert.AreEqual(0.006m, book.BestBid);
        Assert.AreEqual(0.007m, book.BestAsk);
        Assert.AreEqual(0.001m, book.Spread);
        Assert.AreEqual(2, book.Bids.Count);
        Assert.AreEqual(0.006m, book.Bids[0].Price);
        Assert.AreEqual(0.005m, book.Bids[1].Price);
        Assert.AreEqual(0.007m, book.Asks[0].Price);
        Assert.AreEqual(0.008m, book.Asks[1].Price);
        Assert.AreEqual(200m, book.Bids[0].Size);
        Assert.AreEqual(1.2m, book.Bids[0].Notional);
        Assert.AreEqual(5m, book.MinOrderSize);
        Assert.AreEqual(0.001m, book.TickSize);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1797275536089), book.ExchangeTimestamp);
        Assert.AreEqual(TokenId, Query(new HttpRequestMessage(HttpMethod.Get, handler.RequestUrls.Single()), "token_id"));
    }

    [TestMethod]
    public async Task GetPriceHistoryAsync_FollowsCursorUntilWindowIsComplete()
    {
        const string firstPage = """
            {
              "data": [{ "timestamp": 1796673600, "price": 0.0095, "resolution_seconds": 3600 }],
              "pagination": { "limit": 1000, "has_more": true, "next_cursor": "next-page" }
            }
            """;
        const string secondPage = """
            {
              "data": [{ "timestamp": 1796677200, "price": 0.008, "resolution_seconds": 3600 }],
              "pagination": { "limit": 1000, "has_more": false, "next_cursor": null }
            }
            """;
        var (client, handler) = CreateClient(request =>
            StubHttpHandler.Json(Query(request, "cursor").Length == 0 ? firstPage : secondPage));

        var result = await client.GetPriceHistoryAsync(Outcome, days: 7);

        var history = result.Data;
        Assert.AreEqual(TokenId, history.OutcomeId);
        Assert.AreEqual(ConditionId, history.MarketId);
        Assert.AreEqual(TimeSpan.FromDays(7), history.WindowEnd - history.WindowStart);
        Assert.HasCount(2, history.Points);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1796673600), history.Points[0].Timestamp);
        Assert.AreEqual(0.0095m, history.Points[0].Price);
        Assert.AreEqual(3600, history.Points[0].ResolutionSeconds);
        Assert.HasCount(2, handler.RequestUrls);

        var firstUri = new Uri(handler.RequestUrls[0]);
        Assert.AreEqual("/v2/prices-history", firstUri.AbsolutePath);
        var firstQuery = HttpUtility.ParseQueryString(firstUri.Query);
        Assert.AreEqual(TokenId, firstQuery["token_id"]);
        Assert.AreEqual("3600", firstQuery["bucket_seconds"]);
        Assert.IsNotNull(firstQuery["start"]);
        Assert.IsNotNull(firstQuery["end"]);
        Assert.IsNull(firstQuery["interval"]);

        var secondQuery = HttpUtility.ParseQueryString(new Uri(handler.RequestUrls[1]).Query);
        Assert.AreEqual("next-page", secondQuery["cursor"]);
    }

    [TestMethod]
    public async Task GetResolutionsAsync_MapsPayoutPerShareAndKeepsMissingFieldsUnknown()
    {
        const string json = """
            {
              "data": [
                {
                  "condition_id": "0xfd0fb47daa40f79ed1bd8a0645d028c4583391b70860e4447f93b3b9fe797865",
                  "status": "resolved",
                  "payouts": [1000000, 0],
                  "resolved_at": "2026-12-14T12:34:56Z",
                  "expected_settlement_time": "2026-12-14T12:00:00Z",
                  "was_disputed": false
                },
                {
                  "condition_id": "0xdd22472e552920b8438158ea7238bfadfa4f736aa4cee91a6b86c39ead110917",
                  "status": "posed",
                  "was_disputed": false
                }
              ]
            }
            """;
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json(json));
        var conditionIds = new[]
        {
            ConditionId,
            "0xdd22472e552920b8438158ea7238bfadfa4f736aa4cee91a6b86c39ead110917"
        };

        var result = await client.GetResolutionsAsync([.. conditionIds.Select(id => new PredictionMarketRef(id))]);

        var resolutions = result.Data;
        Assert.HasCount(2, resolutions);
        var resolved = resolutions[0];
        Assert.AreEqual("resolved", resolved.Status);
        Assert.HasCount(2, resolved.Outcomes);
        Assert.AreEqual(1m, resolved.Outcomes[0].PayoutPerShare);
        Assert.AreEqual(0m, resolved.Outcomes[1].PayoutPerShare);
        Assert.IsTrue(resolved.Outcomes[0].IsWinner);
        Assert.IsFalse(resolved.Outcomes[1].IsWinner);
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-14T12:34:56Z"), resolved.ResolvedAt);
        var pending = resolutions[1];
        Assert.AreEqual("posed", pending.Status);
        Assert.IsEmpty(pending.Outcomes);
        Assert.IsNull(pending.ResolvedAt);
        var uri = new Uri(handler.RequestUrls.Single());
        Assert.AreEqual("/v2/resolutions", uri.AbsolutePath);
        Assert.AreEqual(string.Join(",", conditionIds), Query(new HttpRequestMessage(HttpMethod.Get, uri.ToString()), "condition"));
    }

    [TestMethod]
    public async Task GetResolutionsAsync_NoRows_ReturnsEmptyList()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json("""{"data":[]}"""));

        var result = await client.GetResolutionsAsync(
            [new PredictionMarketRef(ConditionId)]);

        Assert.IsEmpty(result.Data);
    }

    [TestMethod]
    public async Task HttpError_ThrowsFriendlyExceptionInsteadOfReturningEmptyData()
    {
        var (client, _) = CreateClient(_ => StubHttpHandler.Json("{}", HttpStatusCode.InternalServerError));

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => client.GetEventAsync("770451"));

        Assert.Contains("Polymarket", exception.Message);
        Assert.Contains("500", exception.Message);
    }
}
