using HyperLiquid.Net;
using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Hyperliquid 主网（实盘）与测试网（模拟）的接入：工厂声明的模式必须与环境支持矩阵一致，
/// 两个环境各自指向对应的网络——真钱订单发到测试网或测试订单发到主网，都是这里要挡住的接线错误。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HyperliquidExchangeClientFactoryTest
{
    private static HyperliquidExchangeClientFactory CreateFactory()
    {
        var http = new StubHttpHandler(_ => StubHttpHandler.Json("{}"));
        return new HyperliquidExchangeClientFactory(
            new Mock<IHyperliquidCredentialStore>().Object,
            http.CreateFactory(_ => new Uri("https://hl.test")),
            NullLoggerFactory.Instance,
            _ => throw new NotSupportedException("工厂测试不访问交易库"),
            new BinanceMarketDataService(
                http.CreateFactory(_ => new Uri("https://fapi.binance.com")),
                NullLogger<BinanceMarketDataService>.Instance,
                new MemoryCache(new MemoryCacheOptions())));
    }

    [TestMethod]
    public void SupportedModes_ShouldMatchTheEnvironmentSupportMatrix()
    {
        var factory = CreateFactory();

        foreach (var mode in Enum.GetValues<TradingMode>())
        {
            Assert.AreEqual(
                TradingEnvironmentKeys.IsSupported(factory.Venue, mode),
                factory.SupportedModes.Contains(mode),
                $"{mode}：能造客户端的模式必须与「环境可选」一致，否则要么选了没有客户端，要么有客户端却选不到");
        }
    }

    [TestMethod]
    public void Create_ShouldBuildOneClientPerNetworkAndNameThemApart()
    {
        var factory = CreateFactory();

        var mainnet = factory.Create(TradingMode.LiveFutures);
        var testnet = factory.Create(TradingMode.FuturesTestnet);

        Assert.AreEqual("Hyperliquid 主网", mainnet.ExchangeName);
        Assert.AreEqual("Hyperliquid 测试网", testnet.ExchangeName);
        Assert.IsTrue(mainnet.IsFutures);
        Assert.IsFalse(mainnet.SupportsTrailingStop, "主网与测试网同构，同样没有交易所侧追踪止损");
    }

    [TestMethod]
    [DataRow(TradingMode.LiveSpot)]
    [DataRow(TradingMode.SpotDemo)]
    public void Create_ForSpotModes_ShouldThrow(TradingMode mode)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CreateFactory().Create(mode));
    }

    [TestMethod]
    public async Task CreatePriceFeed_ShouldBuildOneFeedPerNetworkBoundToItsOwnEnvironment()
    {
        await using var factory = CreateFactory();

        var mainnet = factory.CreatePriceFeed(TradingMode.LiveFutures);
        var testnet = factory.CreatePriceFeed(TradingMode.FuturesTestnet);

        Assert.AreEqual(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures), mainnet.Environment);
        Assert.AreEqual(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet), testnet.Environment);
        Assert.AreEqual(PriceKind.Mid, mainnet.PriceKind, "Hyperliquid 推送的是买一卖一中间价，口径要如实标出");
        Assert.AreNotSame(mainnet, testnet);
    }

    [TestMethod]
    [DataRow(TradingMode.LiveSpot)]
    [DataRow(TradingMode.SpotDemo)]
    public async Task CreatePriceFeed_ForSpotModes_ShouldThrow(TradingMode mode)
    {
        await using var factory = CreateFactory();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => factory.CreatePriceFeed(mode));
    }

    [TestMethod]
    public void EnvironmentOf_ShouldPointMainnetAtTheLiveNetworkAndTestnetAtTheTestNetwork()
    {
        var mainnet = HyperliquidSdk.EnvironmentOf(TradingMode.LiveFutures);
        var testnet = HyperliquidSdk.EnvironmentOf(TradingMode.FuturesTestnet);

        Assert.AreEqual(HyperLiquidEnvironment.Live.RestClientAddress, mainnet.RestClientAddress);
        Assert.AreEqual(HyperLiquidEnvironment.Testnet.RestClientAddress, testnet.RestClientAddress);
        Assert.IsFalse(
            mainnet.RestClientAddress.Contains("testnet", StringComparison.OrdinalIgnoreCase),
            "主网环境的地址里出现 testnet：真实订单会被发到测试网");
        Assert.IsTrue(
            testnet.RestClientAddress.Contains("testnet", StringComparison.OrdinalIgnoreCase),
            "测试网环境的地址里没有 testnet：测试订单会被发到主网，动用真实资金");
    }
}
