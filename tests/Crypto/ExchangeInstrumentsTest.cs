using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Crypto;

[TestClass]
[TestCategory("Unit")]
public sealed class ExchangeInstrumentsTest
{
    private const string SpotExchangeInfo = """
        {"symbols":[
          {"symbol":"BTCUSDT","status":"TRADING","quoteAsset":"USDT","isSpotTradingAllowed":true},
          {"symbol":"ETHUSDT","status":"TRADING","quoteAsset":"USDT","isSpotTradingAllowed":true},
          {"symbol":"BTCUSDC","status":"TRADING","quoteAsset":"USDC","isSpotTradingAllowed":true},
          {"symbol":"SUSPENDEDUSDT","status":"BREAK","quoteAsset":"USDT","isSpotTradingAllowed":true},
          {"symbol":"HIDDENUSDT","status":"TRADING","quoteAsset":"USDT","isSpotTradingAllowed":false}]}
        """;

    private const string FuturesExchangeInfo = """
        {"symbols":[
          {"symbol":"BTCUSDT","status":"TRADING","quoteAsset":"USDT","contractType":"PERPETUAL"},
          {"symbol":"ETHUSDT","status":"TRADING","quoteAsset":"USDT","contractType":"PERPETUAL"},
          {"symbol":"BTCUSDC","status":"TRADING","quoteAsset":"USDC","contractType":"PERPETUAL"},
          {"symbol":"BTCUSDT-261226","status":"TRADING","quoteAsset":"USDT","contractType":"CURRENT_QUARTER"},
          {"symbol":"SUSPENDEDUSDT","status":"BREAK","quoteAsset":"USDT","contractType":"PERPETUAL"}]}
        """;

    private static IBinanceAuthService Auth() => Mock.Of<IBinanceAuthService>();

    [TestMethod]
    public async Task Binance_Spot_ShouldOnlyReturnTradingUsdtSpotSymbols()
    {
        var service = new BinanceSpotAccountService(
            Factory(SpotExchangeInfo), NullLogger<BinanceSpotAccountService>.Instance, Auth(),
            $"spot-{Guid.NewGuid():N}", string.Empty);

        var symbols = await service.GetTradableSymbolsAsync();

        CollectionAssert.AreEquivalent(new[] { "BTCUSDT", "ETHUSDT" }, symbols.ToArray());
    }

    [TestMethod]
    public async Task Binance_Futures_ShouldOnlyReturnTradingUsdtPerpetualSymbols()
    {
        var service = new BinanceFuturesAccountService(
            Factory(FuturesExchangeInfo), NullLogger<BinanceFuturesAccountService>.Instance, Auth(),
            $"futures-{Guid.NewGuid():N}", string.Empty);

        var symbols = await service.GetTradableSymbolsAsync();

        CollectionAssert.AreEquivalent(new[] { "BTCUSDT", "ETHUSDT" }, symbols.ToArray());
    }

    [TestMethod]
    public async Task Binance_ShouldUseTheCurrentEnvironmentClientAndEndpoint()
    {
        var requestedClients = new List<string>();
        var requestedPaths = new List<string>();
        var handler = new StubHttpHandler(request =>
        {
            requestedPaths.Add(request.RequestUri!.AbsolutePath);
            return StubHttpHandler.Json(FuturesExchangeInfo);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns((string name) =>
            {
                requestedClients.Add(name);
                return new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://binance.test") };
            });

        var liveClientName = $"live-{Guid.NewGuid():N}";
        var testnetClientName = $"testnet-{Guid.NewGuid():N}";
        var live = new BinanceFuturesAccountService(
            factory.Object, NullLogger<BinanceFuturesAccountService>.Instance, Auth(),
            liveClientName, string.Empty);
        var testnet = new BinanceFuturesAccountService(
            factory.Object, NullLogger<BinanceFuturesAccountService>.Instance, Auth(),
            testnetClientName, "Testnet ");

        await live.GetTradableSymbolsAsync();
        await testnet.GetTradableSymbolsAsync();

        CollectionAssert.AreEquivalent(new[] { liveClientName, testnetClientName }, requestedClients);
        CollectionAssert.AreEqual(new[] { "/fapi/v1/exchangeInfo", "/fapi/v1/exchangeInfo" }, requestedPaths);
    }

    [TestMethod]
    public async Task Binance_RequestFailure_ShouldThrowInsteadOfReturningEmptySymbols()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"code":-1000,"msg":"failed"}""", System.Net.HttpStatusCode.BadGateway));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://binance.test") });
        var service = new BinanceFuturesAccountService(
            factory.Object, NullLogger<BinanceFuturesAccountService>.Instance, Auth(),
            $"failure-{Guid.NewGuid():N}", string.Empty);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => service.GetTradableSymbolsAsync());
    }

    [TestMethod]
    public async Task Okx_ShouldOnlyReturnLiveUsdtLinearSwaps()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/public/instruments", OkxTestHost.Data(
            """{"instId":"BTC-USDT-SWAP","state":"live","ctVal":"0.01","lotSz":"0.01","tickSz":"0.1"}""",
            """{"instId":"ETH-USDT-SWAP","state":"live","ctVal":"0.1","lotSz":"0.1","tickSz":"0.01"}""",
            """{"instId":"OLD-USDT-SWAP","state":"expired","ctVal":"1","lotSz":"1","tickSz":"0.1"}""",
            """{"instId":"BTC-USDC-SWAP","state":"live","ctVal":"0.01","lotSz":"0.01","tickSz":"0.1"}"""));

        var instruments = (IExchangeInstruments)host.Client;
        var symbols = await instruments.GetTradableSymbolsAsync();

        CollectionAssert.AreEquivalent(new[] { "BTCUSDT", "ETHUSDT" }, symbols.ToArray());
    }

    [TestMethod]
    public async Task Okx_RequestFailure_ShouldThrowInsteadOfReturningEmptySymbols()
    {
        using var host = new OkxTestHost();
        host.On("GET", "/api/v5/public/instruments",
            """{"code":"50001","msg":"failed","data":[]}""");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ((IExchangeInstruments)host.Client).GetTradableSymbolsAsync());
    }

    [TestMethod]
    public async Task Hyperliquid_RequestFailure_ShouldThrowInsteadOfReturningEmptySymbols()
    {
        using var host = new HyperliquidTestHost();
        host.OnTransportFailure("info:metaAndAssetCtxs");

        await Assert.ThrowsAsync<Exception>(() =>
            ((IExchangeInstruments)host.Client).GetTradableSymbolsAsync());
    }

    [TestMethod]
    public async Task Hyperliquid_ShouldExcludeDelistedContracts()
    {
        using var host = new HyperliquidTestHost();
        var instruments = (IExchangeInstruments)host.Client;

        var symbols = await instruments.GetTradableSymbolsAsync();

        CollectionAssert.AreEquivalent(new[] { "BTCUSDT", "ETHUSDT", "kPEPEUSDT" }, symbols.ToArray());
        Assert.IsFalse(symbols.Contains("OLDCOINUSDT"));
    }

    private static IHttpClientFactory Factory(string exchangeInfo) =>
        new StubHttpHandler(_ => StubHttpHandler.Json(exchangeInfo)).CreateFactory(_ => new Uri("https://binance.test"));
}
