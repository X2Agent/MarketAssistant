using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders;
using MarketAssistant.Services.Trading.Exchanges.PriceFeeds;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges;

/// <summary>
/// Binance 交易所客户端工厂：按交易模式构建独立的鉴权/账户/客户端实例（P1-5）。
/// 实盘合约复用现货实盘 API Key（同一账户，需在 binance.com 开启合约权限）。
/// </summary>
public sealed class BinanceExchangeClientFactory(
    ITradingCredentialStore credentialStore,
    IHttpClientFactory httpClientFactory,
    ILoggerFactory loggerFactory,
    BinanceWebSocketService webSocketService) : IExchangeClientFactory
{
    private readonly ITradingCredentialStore _credentialStore = credentialStore;
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;

    public TradingVenue Venue => TradingVenue.Binance;

    public IReadOnlyCollection<TradingMode> SupportedModes { get; } =
        [TradingMode.LiveSpot, TradingMode.LiveFutures, TradingMode.FuturesTestnet, TradingMode.SpotDemo];

    /// <summary>四个环境共用应用里那一条币安行情连接，各自带环境前缀的订阅方标识。</summary>
    public IVenuePriceFeed CreatePriceFeed(TradingMode tradingMode) => SupportedModes.Contains(tradingMode)
        ? new BinanceVenuePriceFeed(new TradingEnvironment(Venue, tradingMode), webSocketService)
        : throw new ArgumentOutOfRangeException(nameof(tradingMode), tradingMode, "不支持的交易模式");

    public bool IsConfigured(TradingMode tradingMode) => _credentialStore.IsConfigured(Venue, tradingMode);

    /// <summary>只有现货环境有用户数据流（成交回报推送）；合约环境靠周期轮询对账。</summary>
    public IOrderUpdateStream? CreateOrderUpdateStream(TradingMode tradingMode) =>
        tradingMode is TradingMode.LiveSpot or TradingMode.SpotDemo
            ? new BinanceUserDataStreamService(
                _httpClientFactory,
                _credentialStore,
                new TradingEnvironment(Venue, tradingMode),
                _loggerFactory.CreateLogger<BinanceUserDataStreamService>())
            : null;

    /// <summary>构建指定交易模式的 Binance 客户端。</summary>
    public IExchangeClient Create(TradingMode tradingMode) => tradingMode switch
    {
        TradingMode.LiveSpot => CreateLiveSpot(),
        TradingMode.SpotDemo => CreateSpotDemo(),
        TradingMode.LiveFutures => CreateLiveFutures(),
        TradingMode.FuturesTestnet => CreateFuturesTestnet(),
        _ => throw new ArgumentOutOfRangeException(nameof(tradingMode), tradingMode, "不支持的交易模式"),
    };

    private IExchangeClient CreateLiveSpot()
    {
        var auth = CreateAuth(TradingMode.LiveSpot, "Binance", "Binance", "/api/v3/time");
        var account = new BinanceSpotAccountService(
            _httpClientFactory,
            _loggerFactory.CreateLogger<BinanceSpotAccountService>(),
            auth,
            "Binance",
            string.Empty);
        return new BinanceExchangeClient(account, "Binance");
    }

    private IExchangeClient CreateSpotDemo()
    {
        var auth = CreateAuth(TradingMode.SpotDemo, "Binance Spot Demo", "BinanceSpotDemo", "/api/v3/time");
        var account = new BinanceSpotAccountService(
            _httpClientFactory,
            _loggerFactory.CreateLogger<BinanceSpotAccountService>(),
            auth,
            "BinanceSpotDemo",
            "Demo ");
        return new BinanceExchangeClient(account, "Binance Spot Demo");
    }

    private IExchangeClient CreateLiveFutures()
    {
        // 实盘合约复用现货实盘 API Key（同一账户，需在 binance.com 开启合约权限）
        var auth = CreateAuth(TradingMode.LiveFutures, "Binance Futures", "BinanceFutures", "/fapi/v1/time");
        var account = new BinanceFuturesAccountService(
            _httpClientFactory,
            _loggerFactory.CreateLogger<BinanceFuturesAccountService>(),
            auth,
            "BinanceFutures",
            string.Empty);
        return new BinanceFuturesExchangeClient(account, "Binance Futures");
    }

    private IExchangeClient CreateFuturesTestnet()
    {
        var auth = CreateAuth(TradingMode.FuturesTestnet, "Binance Futures Testnet", "BinanceFuturesTestnet", "/fapi/v1/time");
        var account = new BinanceFuturesAccountService(
            _httpClientFactory,
            _loggerFactory.CreateLogger<BinanceFuturesAccountService>(),
            auth,
            "BinanceFuturesTestnet",
            "Testnet ");
        return new BinanceFuturesExchangeClient(account, "Binance Futures Testnet");
    }

    private BinanceAuthService CreateAuth(
        TradingMode tradingMode,
        string label,
        string httpClientName,
        string pingPath)
        => new(
            _credentialStore,
            tradingMode,
            label,
            _httpClientFactory,
            httpClientName,
            pingPath,
            _loggerFactory.CreateLogger<BinanceAuthService>());
}

