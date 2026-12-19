using System.Globalization;
using System.Web;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Tools.Prediction;
using MarketAssistant.DataProviders.Polymarket;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Prediction;
using MarketAssistant.Services.Market;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

[TestClass]
[TestCategory("Unit")]
public sealed class PredictionToolsTest
{
    [TestMethod]
    public void GetFunctions_ExposesExactlyFiveReadOnlyTools()
    {
        var tools = CreateTools();

        var functions = tools.GetFunctions().ToList();

        Assert.HasCount(5, functions);
        CollectionAssert.AreEquivalent(
            new[]
            {
                "SearchEvents", "GetEventDetails", "GetOrderBook",
                "GetProbabilityHistory", "GetResolutionState"
            },
            functions.Select(function => function.Name).ToArray());
        Assert.IsTrue(functions.All(function => function is AIFunction));
    }

    [TestMethod]
    public async Task SearchEvents_ClampsLimitAndForwardsArguments()
    {
        var (client, handler) = CreateClient(request =>
            StubHttpHandler.Json(request.RequestUri!.AbsolutePath == "/public-search"
                ? """{"events":[]}"""
                : "[]"));
        var tools = CreateTools(client);

        await tools.SearchEventsAsync("election", includeClosed: true, limit: 500);

        var query = HttpUtility.ParseQueryString(new Uri(handler.RequestUrls.Single()).Query);
        Assert.AreEqual("election", query["q"]);
        Assert.AreEqual("20", query["limit_per_page"]);
        Assert.IsNull(query["events_status"]);
    }

    [TestMethod]
    public async Task GetResolutionState_RejectsMoreThanTwentyMarketsInsteadOfSilentlyDroppingThem()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json("[]"));
        var tools = CreateTools(client);
        var ids = Enumerable.Range(0, 21).Select(index => $"0x{index:x64}").ToArray();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => tools.GetResolutionStateAsync(ids));

        Assert.Contains("20", exception.Message);
        Assert.IsEmpty(handler.RequestUrls);
    }

    [TestMethod]
    public async Task EmptyIdentifiers_AreRejectedBeforeSendingRequest()
    {
        var (client, handler) = CreateClient(_ => StubHttpHandler.Json("[]"));
        var tools = CreateTools(client);

        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => tools.GetEventDetailsAsync(" "));
        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => tools.GetOrderBookAsync("", 0, "token"));
        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => tools.GetProbabilityHistoryAsync("market", 2, "token"));
        await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => tools.GetResolutionStateAsync(null!));

        Assert.IsEmpty(handler.RequestUrls);
    }

    [TestMethod]
    public async Task GetOrderBook_ClampsReturnedDepthToTwentyLevelsPerSide()
    {
        var levels = Enumerable.Range(0, 25)
            .Select(index => $$"""{"price":"{{(0.01m + index * 0.001m).ToString(CultureInfo.InvariantCulture)}}","size":"1"}""");
        var bookJson = $$"""{"bids":[{{string.Join(',', levels)}}],"asks":[]}""";
        var (client, _) = CreateClient(_ => StubHttpHandler.Json(bookJson));
        var tools = CreateTools(client);

        var result = await tools.GetOrderBookAsync(
            "condition", 0, "token", depth: 100);

        Assert.HasCount(20, result.Data!.Bids);
    }

    [TestMethod]
    public void PredictionModule_RegistersReadOnlyPolymarketSourceAndCapabilities()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        new PredictionMarketModule().Register(services);

        Assert.AreEqual(MarketType.Prediction, new PredictionMarketModule().MarketType);
        Assert.IsTrue(services.Any(descriptor =>
            descriptor.IsKeyedService && descriptor.ServiceType == typeof(IMarketCapability)));
        Assert.IsTrue(services.Any(descriptor =>
            descriptor.IsKeyedService && descriptor.ServiceType == typeof(IPredictionDataTools)));
        Assert.AreEqual(1, services.Count(descriptor =>
            descriptor.ServiceType == typeof(PolymarketClient)));
        Assert.AreEqual(1, services.Count(descriptor =>
            descriptor.ServiceType == typeof(IPredictionMarketSource)));
        Assert.IsFalse(services.Any(descriptor =>
            descriptor.IsKeyedService && descriptor.ServiceType == typeof(IBasicDataTools)));
        Assert.IsFalse(services.Any(descriptor =>
            descriptor.IsKeyedService && descriptor.ServiceType == typeof(ITradingExecutionTools)));
    }

    private static PredictionTools CreateTools(PolymarketClient? client = null)
    {
        client ??= CreateClient(_ => StubHttpHandler.Json("[]")).Client;
        return new PredictionTools(client, NullLogger<PredictionTools>.Instance);
    }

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
}
