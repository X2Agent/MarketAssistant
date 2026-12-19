using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.DataProviders;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.PriceAlert;

public sealed partial class PriceAlertService
{
    /// <summary>确认级告警条件解除后释放交易联动门（fire-and-forget，异常仅记录）。</summary>
    private async Task RaiseAlertClearedSafeAsync(PriceAlertRule rule)
    {
        try
        {
            await _alertCenterService.RaiseAlertClearedAsync(
                AlertSource.PriceAlert, rule.MarketType, rule.AssetCode, BuildAlertTitle(rule));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "解除价格告警交易联动失败: {RuleId}", rule.Id);
        }
    }

    /// <summary>价格告警统一上报告警中心（fire-and-forget，异常仅记录，不阻断行情链路）。</summary>
    private async Task RaiseAlertSafeAsync(
        PriceAlertRule rule, decimal lastPrice, decimal? changePercent, AlertRuleMetric? metric = null)
    {
        try
        {
            await _alertCenterService.RaiseAlertAsync(new AlertEvent
            {
                MarketType = rule.MarketType,
                Symbol = rule.AssetCode,
                Level = rule.TradingImpact == AlertTradingImpact.RequireConfirmation
                    ? AlertLevel.Critical
                    : AlertLevel.Warning,
                Source = AlertSource.PriceAlert,
                Title = BuildAlertTitle(rule),
                Content = metric != null
                    ? BuildIndicatorAlertContent(rule, metric)
                    : BuildAlertContent(rule, lastPrice, changePercent),
                // 一次性规则触发即停用，不存在"持续触发中"状态，不登记交易联动门，
                // 否则门随规则停用后永不释放，该标的 AI 信号会被永久强制人工确认
                TradingImpact = rule.IsOneTime ? AlertTradingImpact.None : rule.TradingImpact
            });
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "上报价格告警失败: {RuleId}", rule.Id);
        }
    }

    /// <summary>
    /// 异步释放：取消轮询并等待后台任务收尾，超时（5 秒）后不再等待；
    /// OperationCanceledException 属正常取消路径，静默处理，其余异常记录后不重抛。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _wsService.PriceUpdated -= OnCryptoPriceUpdated;
        _ = _wsService.UnsubscribeAllAsync(WebSocketSubscriberKeys.PriceAlerts);
        _pollingCts.Cancel();
        try
        {
            await Task.WhenAll(
                    _pollingTask ?? Task.CompletedTask,
                    _chainTokenPollingTask ?? Task.CompletedTask,
                    _subscriptionTask ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            // 正常取消路径
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "价格预警服务后台任务清理异常（已忽略）");
        }

        _subscriptionLock.Dispose();
        _pollingCts.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 同步释放：与异步释放同一套清理逻辑。经线程池等待，避免在 UI 线程同步等待造成死锁。
    /// </summary>
    public void Dispose()
    {
        Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();
    }
}
