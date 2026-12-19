using System.Collections.Concurrent;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Services.Trading.Exchanges.PriceFeeds;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges;

/// <summary>
/// OKX 交易所客户端工厂：按交易模式构建带独立鉴权的客户端实例。
/// </summary>
/// <remarks>
/// OKX 只有合约（<see cref="TradingMode.LiveFutures"/> 与 <see cref="TradingMode.FuturesTestnet"/>）。
/// 两者的区别不是域名，而是请求头 <c>x-simulated-trading: 1</c>——由 <see cref="OkxAuthService"/> 按模式决定，
/// 不在这里拼 URL，避免"以为切到了模拟盘其实在动真钱"。
/// 价格推送是另一回事：模拟盘有自己的公共行情主机，见 <see cref="OkxVenuePriceFeed.EndpointOf"/>。
/// </remarks>
public sealed class OkxExchangeClientFactory(
    ITradingCredentialStore credentialStore,
    IHttpClientFactory httpClientFactory,
    OkxClient publicClient,
    IMemoryCache memoryCache,
    ILoggerFactory loggerFactory) : IExchangeClientFactory, IAsyncDisposable, IDisposable
{
    private readonly ConcurrentBag<OkxVenuePriceFeed> _priceFeeds = [];

    public TradingVenue Venue => TradingVenue.Okx;

    public IReadOnlyCollection<TradingMode> SupportedModes { get; } =
        [TradingMode.LiveFutures, TradingMode.FuturesTestnet];

    public bool IsConfigured(TradingMode tradingMode) => credentialStore.IsConfigured(Venue, tradingMode);

    public IVenuePriceFeed CreatePriceFeed(TradingMode tradingMode)
    {
        var feed = new OkxVenuePriceFeed(
            tradingMode,
            OkxVenuePriceFeed.EndpointOf(tradingMode),
            loggerFactory.CreateLogger<OkxVenuePriceFeed>());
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
        if (!SupportedModes.Contains(tradingMode))
            throw new ArgumentOutOfRangeException(nameof(tradingMode), tradingMode, "OKX 只支持合约模式");

        var isSimulated = tradingMode != TradingMode.LiveFutures;
        var label = isSimulated ? "OKX 模拟合约" : "OKX 实盘合约";

        var auth = new OkxAuthService(
            credentialStore,
            tradingMode,
            httpClientFactory,
            loggerFactory.CreateLogger<OkxAuthService>());

        // 合约规格走公共行情客户端并共享同一份内存缓存：实盘与模拟盘的合约面值、步长相同，没必要各取一份
        var account = new OkxAccountService(
            auth,
            publicClient,
            memoryCache,
            httpClientFactory,
            loggerFactory.CreateLogger<OkxAccountService>());

        return new OkxExchangeClient(account, label, isSimulated);
    }
}
