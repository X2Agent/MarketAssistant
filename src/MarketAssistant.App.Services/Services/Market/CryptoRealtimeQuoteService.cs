using System.Collections.Concurrent;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;
using static MarketAssistant.Infrastructure.Core.CryptoSymbolConverter;

namespace MarketAssistant.Services.Market;

/// <summary>
/// 虚拟币市场的实时行情订阅实现：币安交易对包装 <see cref="BinanceWebSocketService"/>，
/// 对外使用应用层资产代码（如 BTC），内部完成 code ↔ Binance 交易对的双向转换；
/// 链上代币键（<c>chain:address</c>）没有推送源，由后台每 15 秒批量轮询 DEX 行情后以同一事件发出。
/// </summary>
public sealed class CryptoRealtimeQuoteService : IRealtimeQuoteService, IDisposable
{
    /// <summary>链上代币行情轮询间隔；首次有链上代币订阅时才读取，测试可在构造时缩短。</summary>
    internal TimeSpan ChainTokenPollInterval { get; init; } = TimeSpan.FromSeconds(15);

    private readonly BinanceWebSocketService _wsService;
    private readonly ChainTokenMarketService _chainTokenMarketService;
    private readonly ILogger<CryptoRealtimeQuoteService> _logger;

    /// <summary>Binance 交易对（小写）→ 应用层资产代码。推送回调据此还原为调用方订阅时的代码。</summary>
    private readonly ConcurrentDictionary<string, string> _codeBySymbol = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>订阅方 → 其订阅的链上代币规范键（整体替换语义，与币安订阅一致）。</summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _chainKeysBySubscriber = new();

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _pollLoopSync = new();
    private Task? _pollLoop;

    public event Action<string, decimal, decimal>? PriceUpdated;

    public CryptoRealtimeQuoteService(
        BinanceWebSocketService wsService,
        ChainTokenMarketService chainTokenMarketService,
        ILogger<CryptoRealtimeQuoteService> logger)
    {
        _wsService = wsService;
        _chainTokenMarketService = chainTokenMarketService;
        _logger = logger;
        _wsService.PriceUpdated += OnWebSocketPriceUpdated;
    }

    public Task SubscribeAsync(string subscriberKey, IEnumerable<string> codes)
    {
        var codeList = codes as IList<string> ?? [.. codes];
        var exchangeCodes = codeList.Where(code => !CryptoAssetRef.IsChainToken(code)).ToList();

        SetChainTokenSubscription(
            subscriberKey,
            [.. codeList.Where(CryptoAssetRef.IsChainToken).Select(code => CryptoAssetRef.Parse(code).Key).Distinct()]);

        foreach (var code in exchangeCodes)
        {
            _codeBySymbol[ToBinanceFormat(code)] = code;
        }
        return _wsService.SubscribeAsync(subscriberKey, exchangeCodes.Select(code => ToBinanceFormat(code)));
    }

    public Task UnsubscribeAllAsync(string subscriberKey)
    {
        _chainKeysBySubscriber.TryRemove(subscriberKey, out _);
        return _wsService.UnsubscribeAllAsync(subscriberKey);
    }

    /// <summary>只取消不释放令牌源：轮询循环仍持有其令牌，立即释放会偶发 <see cref="ObjectDisposedException"/>；它不含非托管资源。</summary>
    public void Dispose()
    {
        _wsService.PriceUpdated -= OnWebSocketPriceUpdated;
        _disposeCts.Cancel();
    }

    private void OnWebSocketPriceUpdated(string symbol, decimal lastPrice, decimal changePercent)
    {
        if (_codeBySymbol.TryGetValue(symbol, out var code))
        {
            PriceUpdated?.Invoke(code, lastPrice, changePercent);
        }
    }

    private void SetChainTokenSubscription(string subscriberKey, List<string> keys)
    {
        if (keys.Count == 0)
        {
            _chainKeysBySubscriber.TryRemove(subscriberKey, out _);
            return;
        }

        _chainKeysBySubscriber[subscriberKey] = keys;
        lock (_pollLoopSync)
        {
            _pollLoop ??= Task.Run(() => PollChainTokensAsync(_disposeCts.Token));
        }
    }

    /// <summary>
    /// 链上代币行情轮询循环：首次有订阅时启动，随服务释放结束。无订阅的周期不发请求；
    /// 单个周期失败只记录并等待下一周期。
    /// </summary>
    private async Task PollChainTokensAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(ChainTokenPollInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var keys = _chainKeysBySubscriber.Values.SelectMany(subscribed => subscribed).Distinct().ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            try
            {
                var quotes = await _chainTokenMarketService.GetQuotesAsync(keys, cancellationToken);
                foreach (var quote in quotes.Values)
                {
                    PriceUpdated?.Invoke(quote.Asset.Key, quote.PriceUsd, quote.ChangePercent24h ?? 0m);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "链上代币行情轮询失败，等待下个周期重试（{Count} 个代币）", keys.Count);
            }
        }
    }
}
