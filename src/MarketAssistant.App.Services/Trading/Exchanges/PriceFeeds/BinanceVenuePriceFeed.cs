using MarketAssistant.DataProviders;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Exchanges.PriceFeeds;

/// <summary>
/// 币安价格源：包装全应用共用的 <see cref="BinanceWebSocketService"/>（价格告警、自选、资产页也在用它），
/// 币安的四个交易环境各一个包装实例，共用同一条连接。
/// </summary>
/// <remarks>
/// 订阅方标识加上环境前缀，各环境（以及将来并行运行的各环境监控）的订阅集合彼此独立、互不覆盖。
/// 底层是现货最新价推送：币安合约环境沿用它（既有行为，现货与永续的价差通常很小），因此口径标为 <see cref="PriceKind.Last"/>。
/// 包装实例随应用常驻，事件挂在单例服务上，不需要退订。
/// </remarks>
internal sealed class BinanceVenuePriceFeed : IVenuePriceFeed
{
    private readonly BinanceWebSocketService _webSocketService;
    private readonly string _keyPrefix;

    public BinanceVenuePriceFeed(TradingEnvironment environment, BinanceWebSocketService webSocketService)
    {
        Environment = environment;
        _webSocketService = webSocketService;
        _keyPrefix = $"{TradingEnvironmentKeys.From(environment)}/";

        webSocketService.PriceUpdated += (symbol, price, _) => PriceUpdated?.Invoke(symbol, price);
        webSocketService.ConnectionInterrupted += () => ConnectionInterrupted?.Invoke();
        webSocketService.ConnectionRestored += () => ConnectionRestored?.Invoke();
    }

    public TradingEnvironment Environment { get; }

    public PriceKind PriceKind => PriceKind.Last;

    public event Action<string, decimal>? PriceUpdated;

    public event Action? ConnectionInterrupted;

    public event Action? ConnectionRestored;

    public Task SubscribeAsync(string subscriberKey, IEnumerable<string> instrumentSymbols) =>
        _webSocketService.SubscribeAsync(_keyPrefix + subscriberKey, instrumentSymbols);

    public Task UnsubscribeAllAsync(string subscriberKey) =>
        _webSocketService.UnsubscribeAllAsync(_keyPrefix + subscriberKey);
}
