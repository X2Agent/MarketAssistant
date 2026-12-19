using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;
using static MarketAssistant.Infrastructure.Core.StockSymbolConverter;

namespace MarketAssistant.Applications.PriceAlert;

/// <summary>
/// <see cref="PriceAlertService"/> 的轮询部分：A 股与链上代币没有推送，按固定周期取价后进入规则状态机。
/// </summary>
public sealed partial class PriceAlertService
{
    private async Task PollASharePricesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(ASharePollingInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                List<PriceAlertRule> rules;
                lock (_syncRoot)
                {
                    // 指标类规则由 IndicatorAlertEvaluator 周期评估，不走轮询路径
                    rules = [.. _rules.Where(r =>
                        r.MarketType == MarketType.AShare && r.Enabled && !r.IsIndicatorCondition)];
                }

                // 非交易时段仅评估确认级规则：休市行情无变化，普通规则反复触发无行动价值且浪费轮询请求；
                // 确认级规则映射为 Critical 告警，需保证交易联动门及时登记（弹窗静默由告警中心统一处理）
                if (!AShareTradingHours.IsTradingSession())
                    rules = [.. rules.Where(r => r.TradingImpact == AlertTradingImpact.RequireConfirmation)];

                if (rules.Count == 0)
                    continue;

                // 自选股批量规则在此展开为 (规则, 符号) 对；单标的规则取其 AssetCode
                var evaluations = new List<(PriceAlertRule Rule, string Symbol)>();
                foreach (var rule in rules)
                {
                    if (rule.Scope != AlertScope.Watchlist)
                    {
                        evaluations.Add((rule, rule.AssetCode));
                        continue;
                    }

                    try
                    {
                        var symbols = await _symbolResolver.ResolveWatchlistSymbolsAsync(
                            MarketType.AShare, cancellationToken).ConfigureAwait(false);
                        evaluations.AddRange(symbols.Select(symbol => (rule, symbol)));
                    }
                    catch (Exception ex)
                    {
                        // 自选股查询失败按规则隔离：跳过该规则本轮评估，不影响其它规则
                        Logger.LogWarning(ex, "展开自选股告警规则失败，本轮跳过: {RuleId}", rule.Id);
                    }
                }

                foreach (var (rule, symbol) in evaluations)
                {
                    try
                    {
                        var quote = await GetAShareLatestQuoteAsync(symbol, cancellationToken);
                        if (quote is not null)
                        {
                            if (rule.Scope == AlertScope.Watchlist)
                                EvaluateScopedPriceRule(rule, symbol, quote.Value.Price, quote.Value.ChangePercent);
                            else
                                UpdateRuleQuoteAndEvaluate(rule.Id, quote.Value.Price, quote.Value.ChangePercent);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 行情获取失败按标的隔离：跳过该标的本轮评估，不影响其它标的与后续轮次
                        Logger.LogWarning(ex, "获取 {Symbol} 行情失败，本轮跳过该标的的预警评估", symbol);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "A股预警轮询异常");
        }
    }

    /// <summary>
    /// 获取A股实时行情（财联社 CLS 行情接口，与搜索/详情数据源一致）。
    /// 注意 CLS 的 change 为小数比率（如 -0.0082 表示 -0.82%）。
    /// </summary>
    private async Task<(decimal Price, decimal? ChangePercent)?> GetAShareLatestQuoteAsync(string assetCode, CancellationToken cancellationToken)
    {
        try
        {
            var clsCode = ToClsFormat(assetCode);
            if (string.IsNullOrWhiteSpace(clsCode))
                return null;

            // HTTP 访问与容错解析由 ClsQuoteClient 负责
            var data = await _clsClient.GetStockQuoteAsync(clsCode, "last_px,change", cancellationToken);
            // 非正价格（停牌/无成交/数据缺失，CLS 以 null 或 0 表达）一律拒绝参与预警评估，
            // 否则 0 恒小于正目标价会对停牌股持续误报"跌破"
            if (data is null || data.LastPrice is not { } lastPrice || lastPrice <= 0)
                return null;

            decimal? changePercent = data.Change is { } change && change != 0 ? change * 100 : null;

            return (lastPrice, changePercent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 数据源故障上抛，由调用方按标的隔离；与上方停牌/无报价的 null 语义区分
            throw new FriendlyException($"获取 {assetCode} A股行情失败", ex);
        }
    }

    /// <summary>
    /// 链上代币价格告警轮询：DEX 没有推送，按固定周期取主池报价后进入既有规则状态机。
    /// 单次取价失败只丢弃本轮，下个周期重试，不终止轮询。
    /// </summary>
    private async Task PollChainTokenPricesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_chainTokenPollingInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                List<PriceAlertRule> rules;
                lock (_syncRoot)
                {
                    rules = [.. _rules.Where(r =>
                        r.MarketType == MarketType.Crypto && r.Enabled && !r.IsIndicatorCondition
                        && CryptoAssetRef.IsChainToken(r.AssetCode))];
                }

                if (rules.Count == 0)
                    continue;

                Dictionary<string, ChainTokenQuote> quotes;
                try
                {
                    quotes = await _chainTokenMarketService.GetQuotesAsync(
                        rules.Select(r => r.AssetCode).Distinct(), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "获取链上代币报价失败，本轮跳过预警评估");
                    continue;
                }

                foreach (var rule in rules)
                {
                    try
                    {
                        if (quotes.TryGetValue(rule.AssetCode, out var quote))
                            UpdateRuleQuoteAndEvaluate(rule.Id, quote.PriceUsd, quote.ChangePercent24h);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 规则评估失败按规则隔离：跳过该规则本轮评估，不让轮询线程带着未处理异常退出
                        Logger.LogWarning(ex, "评估链上代币告警规则失败，本轮跳过: {RuleId}", rule.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
