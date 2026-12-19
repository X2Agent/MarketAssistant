using System.Collections.Concurrent;
using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading.Exchanges.PriceFeeds;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// Hyperliquid 客户端工厂。
/// </summary>
/// <remarks>
/// 只做永续：主网（<see cref="TradingMode.LiveFutures"/>，实盘）与测试网（<see cref="TradingMode.FuturesTestnet"/>，模拟），
/// 见 <c>docs/trading.md</c>。
/// 构造客户端不访问网络也不读取凭证——凭证在每次调用时才读取，
/// 所以即便从未配置 Agent 钱包，应用启动时也不会触碰系统钥匙串。
/// </remarks>
public sealed class HyperliquidExchangeClientFactory(
    IHyperliquidCredentialStore credentialStore,
    IHttpClientFactory httpClientFactory,
    ILoggerFactory loggerFactory,
    Func<CancellationToken, Task<SqliteConnection>> openTradingDatabaseAsync,
    BinanceMarketDataService binanceMarketData) : IExchangeClientFactory, IAsyncDisposable, IDisposable
{
    private readonly ConcurrentBag<HyperliquidVenuePriceFeed> _priceFeeds = [];

    public TradingVenue Venue => TradingVenue.Hyperliquid;

    public IReadOnlyCollection<TradingMode> SupportedModes { get; } = [TradingMode.LiveFutures, TradingMode.FuturesTestnet];

    /// <summary>Hyperliquid 的凭证是单独存放的 Agent 钱包，不在交易所 API Key 存储里。</summary>
    public bool IsConfigured(TradingMode tradingMode) => credentialStore.Load(tradingMode) is not null;

    /// <summary>价格推送是只读公开数据流，放在 <c>PriceFeeds</c> 目录，不进下单适配器（适配器只走 REST）。</summary>
    public IVenuePriceFeed CreatePriceFeed(TradingMode tradingMode)
    {
        var feed = new HyperliquidVenuePriceFeed(
            tradingMode,
            HyperliquidVenuePriceFeed.EndpointOf(tradingMode),
            loggerFactory.CreateLogger<HyperliquidVenuePriceFeed>());
        _priceFeeds.Add(feed);
        return feed;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var feed in _priceFeeds)
            await feed.DisposeAsync();
    }

    /// <summary>应用退出时容器同步释放单例用，原因见 <see cref="PriceFeeds.WebSocketPriceFeed.Dispose"/>。</summary>
    public void Dispose()
    {
        foreach (var feed in _priceFeeds)
            feed.Dispose();
    }

    public IExchangeClient Create(TradingMode tradingMode)
    {
        var client = HyperliquidSdk.CreateClient(
            HyperliquidSdk.EnvironmentOf(tradingMode),
            httpClientFactory.CreateClient(HyperliquidSdk.HttpClientName),
            loggerFactory);
        var environmentKey = TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Hyperliquid, tradingMode));

        return new HyperliquidExchangeClient(
            client,
            tradingMode,
            credentialStore,
            new HyperliquidMarkets(client, binanceMarketData, verifyAgainstBinance: tradingMode == TradingMode.LiveFutures),
            new HyperliquidClientOrderIds(openTradingDatabaseAsync, environmentKey));
    }
}
