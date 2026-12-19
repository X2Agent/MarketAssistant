using MarketAssistant.Applications.Crypto;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Crypto;

[TestClass]
public sealed class BinanceUserDataStreamEndpointTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void WebSocketBaseUrl_SpotDemo_ShouldUseDemoStreamHost()
    {
        var url = BinanceUserDataStreamService.GetWebSocketBaseUrl(TradingMode.SpotDemo);

        Assert.AreEqual("wss://demo-stream.binance.com/ws/", url);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void WebSocketBaseUrl_LiveSpot_ShouldUseProductionStreamHost()
    {
        var url = BinanceUserDataStreamService.GetWebSocketBaseUrl(TradingMode.LiveSpot);

        Assert.AreEqual("wss://stream.binance.com:9443/ws/", url);
    }
}
