using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;
using static MarketAssistant.Infrastructure.Core.CryptoSymbolConverter;

namespace MarketAssistant.Applications.PriceAlert;

/// <summary>
/// <see cref="PriceAlertService"/> 的行情订阅部分：按当前启用的虚拟币规则刷新币安 WebSocket 订阅。
/// </summary>
public sealed partial class PriceAlertService
{
    private void QueueCryptoSubscriptionRefresh()
    {
        var nextTask = RefreshCryptoSubscriptionSafeAsync();
        lock (_syncRoot)
        {
            _subscriptionTask = nextTask;
        }
    }

    private async Task RefreshCryptoSubscriptionSafeAsync()
    {
        await _subscriptionLock.WaitAsync(_pollingCts.Token);
        try
        {
            List<PriceAlertRule> cryptoRules;
            lock (_syncRoot)
            {
                // 指标类规则不依赖 WS 价格推送（由周期评估器按 K 线取数）；链上代币不是币安交易对，由 DEX 轮询评估
                cryptoRules = [.. _rules.Where(r =>
                    r.MarketType == MarketType.Crypto && r.Enabled && !r.IsIndicatorCondition
                    && !CryptoAssetRef.IsChainToken(r.AssetCode))];
            }

            IReadOnlyList<string> symbols;
            try
            {
                symbols = await _symbolResolver
                    .ResolveAllSymbolsAsync(MarketType.Crypto, cryptoRules, _pollingCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 自选股展开失败时退化为仅订阅单标的规则：批量规则本轮无行情，
                // 但绝不能让整个价格告警的 WS 订阅一起失败
                Logger.LogWarning(ex, "展开自选股告警符号失败，本次仅订阅单标的规则");
                symbols = [.. cryptoRules
                    .Where(r => r.Scope != AlertScope.Watchlist)
                    .Select(r => r.AssetCode)];
            }

            var binanceSymbols = symbols
                .Select(symbol => ToBinanceFormat(symbol))
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            await _wsService.SubscribeAsync(WebSocketSubscriberKeys.PriceAlerts, binanceSymbols);
        }
        catch (OperationCanceledException) when (_pollingCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "WebSocket 订阅失败，价格预警可能无法实时推送");
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }
}
