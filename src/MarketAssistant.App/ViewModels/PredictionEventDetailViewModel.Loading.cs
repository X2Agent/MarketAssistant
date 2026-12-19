using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Prediction;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

public sealed partial class PredictionEventDetailViewModel
{
    private int _historyLoadVersion;

    public async Task LoadAsync(PredictionEventSummary summary)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        _loadToken = cancellation.Token;

        ResetLoadState();
        ResetDetailState();
        OnPropertyChanged(nameof(ShowContent));

        await LoadAsync(async token =>
        {
            PredictionEvent? detail = null;
            if (!string.IsNullOrWhiteSpace(summary.Slug))
                detail = (await _client.GetEventAsync(summary.Slug, token)).Data;
            token.ThrowIfCancellationRequested();
            if (detail is null && !string.IsNullOrWhiteSpace(summary.Id))
                detail = (await _client.GetEventAsync(summary.Id, token)).Data;
            token.ThrowIfCancellationRequested();
            Event = detail;
            OnPropertyChanged(nameof(HasDescription));
            OnPropertyChanged(nameof(DescriptionText));
            OnPropertyChanged(nameof(EventMeta));
            if (detail is null)
            {
                EmptyMessage = "未找到该事件，可能已结束或下线";
                return false;
            }

            foreach (var market in detail.Markets.Where(market => !market.Closed))
                Markets.Add(new PredictionMarketRow(market));
            OnPropertyChanged(nameof(ShowContent));
            OnPropertyChanged(nameof(EventMeta));
            NotifyMarketListChanged();
            if (Markets.Count == 0)
            {
                EmptyMessage = "该事件暂未提供可交易的候选市场";
                return false;
            }

            SelectedMarket = Markets[0];
            await _marketLoadTask;
            await _outcomeLoadTask;
            return true;
        }, "获取预测事件详情", cancellation.Token);
    }

    public void Clear()
    {
        InvalidateActiveLoad();
        var previous = Interlocked.Exchange(ref _loadCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
        _loadToken = default;
        ResetLoadState();
        ResetDetailState();
        SetEmpty("选择左侧事件，查看候选市场、盘口与概率历史");
        OnPropertyChanged(nameof(EventMeta));
    }

    partial void OnSelectedMarketChanged(PredictionMarketRow? value)
    {
        var version = ++_marketLoadVersion;
        _marketLoadTask = Task.CompletedTask;
        Outcomes.Clear();
        SelectedOutcome = null;
        Resolution = null;
        ResolutionError = string.Empty;
        IsResolutionLoading = false;
        NotifyResolutionChanged();
        if (value is null)
            return;

        foreach (var outcome in value.Market.Outcomes)
            Outcomes.Add(new PredictionOutcomeRow(value.Market, outcome));
        SelectedOutcome = Outcomes.FirstOrDefault();
        _marketLoadTask = LoadMarketAsync(value, version, _loadToken);
    }

    partial void OnSelectedOutcomeChanged(PredictionOutcomeRow? value)
    {
        var version = ++_outcomeLoadVersion;
        _historyLoadVersion++;
        _outcomeLoadTask = Task.CompletedTask;
        OrderBook = null;
        History = null;
        OrderBookError = string.Empty;
        HistoryError = string.Empty;
        IsOrderBookLoading = value is not null;
        IsHistoryLoading = value is not null;
        ResetAnalysisState();
        NotifyOutcomeStateChanged();
        if (value is null)
            return;

        _outcomeLoadTask = Task.WhenAll(
            LoadBookAsync(value, version, _loadToken),
            LoadHistoryAsync(value, _historyLoadVersion, _loadToken));
    }

    partial void OnHistoryDaysChanged(int value)
    {
        OnPropertyChanged(nameof(IsOneDayHistory));
        OnPropertyChanged(nameof(IsSevenDayHistory));
        OnPropertyChanged(nameof(IsThirtyDayHistory));
    }

    private async Task ReloadHistoryAsync()
    {
        if (SelectedOutcome is not { } outcome)
            return;

        var version = ++_historyLoadVersion;
        History = null;
        HistoryError = string.Empty;
        IsHistoryLoading = true;
        NotifyOutcomeStateChanged();
        await LoadHistoryAsync(outcome, version, _loadToken);
    }

    private async Task LoadMarketAsync(PredictionMarketRow market, int version, CancellationToken token)
    {
        IsResolutionLoading = true;
        NotifyResolutionChanged();
        try
        {
            var resolutions = await _client.GetResolutionsAsync(
                [new PredictionMarketRef(market.Market.MarketId)], token);
            if (version != _marketLoadVersion)
                return;

            Resolution = resolutions.Data.FirstOrDefault();
            ResolutionError = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _marketLoadVersion)
                return;

            Resolution = null;
            ResolutionError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "加载预测结算状态");
            Logger?.LogWarning(ex, "加载预测结算状态失败: {MarketId}", market.Market.MarketId);
        }
        finally
        {
            if (version == _marketLoadVersion)
            {
                IsResolutionLoading = false;
                NotifyResolutionChanged();
            }
        }
    }

    private async Task LoadBookAsync(PredictionOutcomeRow outcome, int version, CancellationToken token)
    {
        try
        {
            var result = await _client.GetOrderBookAsync(outcome.ToOutcomeRef(), 5, token);
            if (version != _outcomeLoadVersion)
                return;

            OrderBook = result.Data;
            OrderBookError = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _outcomeLoadVersion)
                return;

            OrderBook = null;
            OrderBookError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "加载预测盘口");
            Logger?.LogWarning(ex, "加载预测盘口失败: {OutcomeId}", outcome.OutcomeId);
        }
        finally
        {
            if (version == _outcomeLoadVersion)
            {
                IsOrderBookLoading = false;
                NotifyOutcomeStateChanged();
            }
        }
    }

    private async Task LoadHistoryAsync(PredictionOutcomeRow outcome, int version, CancellationToken token)
    {
        try
        {
            var result = await _client.GetPriceHistoryAsync(outcome.ToOutcomeRef(), HistoryDays, token);
            if (version != _historyLoadVersion)
                return;

            History = result.Data;
            HistoryError = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _historyLoadVersion)
                return;

            History = null;
            HistoryError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "加载预测概率历史");
            Logger?.LogWarning(ex, "加载预测概率历史失败: {OutcomeId}", outcome.OutcomeId);
        }
        finally
        {
            if (version == _historyLoadVersion)
            {
                IsHistoryLoading = false;
                NotifyOutcomeStateChanged();
            }
        }
    }
}
