using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Services.Archive;
using MarketAssistant.Services.Dialog;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

public partial class AgentAnalysisViewModel
{
    private readonly ReportArchiveService _archive;
    private readonly IDialogService _dialogService;
    private int _reportGeneration;

    public OpinionHistoryViewModel OpinionHistory { get; }

    [ObservableProperty] private bool _isOpinionHistoryVisible;
    [ObservableProperty] private bool _isSignalReviewVisible;
    [ObservableProperty] private bool _isLoadingSignalReview;
    [ObservableProperty] private IReadOnlyList<SignalReviewRow> _signalReviews = [];
    [ObservableProperty] private string? _signalReviewMessage;
    [ObservableProperty] private string? _opinionError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTrackOpinion), nameof(HasTrackedOpinion), nameof(HasArchivedReport))]
    private long? _activeReportId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrackingActionText), nameof(TrackingStateText), nameof(CanTrackOpinion), nameof(HasTrackedOpinion))]
    private bool? _opinionPaused;

    public bool HasArchivedReport => ActiveReportId.HasValue;
    public string ReviewMethodText => $"只读模拟：信号后第一根 UTC 日 K 开盘入场，按归档持有期、目标价或止损退出；同根触及目标价和止损时按止损。CEX 单边手续费 {BacktestEngine.FeeRate:P2}、滑点 {BacktestEngine.SlippageRate:P2}，基准为同期 BTC 持有（未扣费用）。DEX 费用不可比，A 股暂不评估，做空判断不代表现货可卖空。逐条显示参考价与状态，不把少量信号视为汇总收益或胜率。";
    public bool CanTrackOpinion => ActiveReportId.HasValue && !OpinionPaused.HasValue;
    public bool HasTrackedOpinion => ActiveReportId.HasValue && OpinionPaused.HasValue;
    public string TrackingActionText => OpinionPaused == true ? "恢复追踪" : "暂停追踪";
    public string TrackingStateText => OpinionPaused == true ? "已暂停" : "追踪中";

    private void ClearOpinion()
    {
        _reportGeneration++;
        ActiveReportId = null;
        OpinionPaused = null;
        OpinionError = null;
        IsSignalReviewVisible = false;
        IsLoadingSignalReview = false;
        SignalReviews = [];
        SignalReviewMessage = null;
    }

    private async Task PrepareOpinionAsync(MarketAnalysisReport report, long? reportId = null)
    {
        var generation = _reportGeneration;
        try
        {
            var id = reportId ?? await _archive.FindReportIdAsync(report);
            var paused = id.HasValue ? await _archive.GetOpinionPausedAsync(id.Value) : null;
            if (_disposed || generation != _reportGeneration)
                return;

            OpinionPaused = paused;
            ActiveReportId = id;
            OpinionError = id.HasValue ? null : "未找到对应归档，无法追踪这份报告。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_disposed || generation != _reportGeneration)
                return;

            Logger?.LogWarning(ex, "读取观点追踪状态失败");
            OpinionError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "读取观点追踪状态");
        }
    }

    [RelayCommand]
    private async Task ToggleOpinionHistoryAsync()
    {
        IsOpinionHistoryVisible = !IsOpinionHistoryVisible;
        if (!IsOpinionHistoryVisible)
            return;

        if (OpinionHistory.SelectedMarket is null)
            OpinionHistory.Reset(MarketContext?.CurrentMarket);
        await OpinionHistory.RefreshAsync();
    }

    [RelayCommand]
    private async Task OpenTrackedOpinionAsync(ReportSummary? summary)
    {
        if (await LoadArchivedOpinionAsync(summary))
            await OpenSignalReviewAsync();
    }

    private async Task OpenOpinionFromHomeAsync(ReportSummary summary)
    {
        OpinionHistory.Reset(summary.MarketType);
        await OpenTrackedOpinionAsync(summary);
    }

    private async Task LoadHistoryReportAsync(ReportSummary? summary) => await LoadArchivedOpinionAsync(summary);

    private async Task<bool> LoadArchivedOpinionAsync(ReportSummary? summary)
    {
        if (summary is null)
            return false;

        var opened = false;
        var generation = ++_reportGeneration;
        await GlobalExceptionHandler.SafeExecuteAsync(async () =>
        {
            var report = await _archive.LoadAsync(summary.Id);
            if (_disposed || generation != _reportGeneration)
                return;
            if (report is null)
                throw new FriendlyException("找不到这份归档报告。");

            ClearOpinion();
            _lastReport = report;
            var originalSubject = string.Equals(StockCode, report.AssetSymbol, StringComparison.OrdinalIgnoreCase)
                && report.MarketType == MarketContext?.CurrentMarket;
            AnalysisReportViewModel.UpdateWithReport(report);
            AnalysisReportViewModel.AssetName = originalSubject ? _assetName : string.Empty;
            AnalysisFailureMessage = string.Empty;
            ApplyTokenUsage(report.Usage);
            CanExportReport = true;
            HasActiveReport = true;
            IsOpinionHistoryVisible = false;
            generation = _reportGeneration;
            await PrepareOpinionAsync(report, summary.Id);
            if (_disposed || generation != _reportGeneration)
                return;

            if (report.MarketType == MarketContext?.CurrentMarket)
            {
                _ = ShowTrackRecordAsync(report);
                if (ChatSidebarViewModel != null)
                    await ChatSidebarViewModel.InitializeWithAnalysisHistory(report.AssetSymbol, report.AnalystMessages);
            }
            else
            {
                IsChatSidebarVisible = false;
                ChatSidebarViewModel?.InitializeEmpty();
            }
            opened = generation == _reportGeneration;
        }, operationName: "加载历史报告", logger: Logger);
        return opened;
    }

    [RelayCommand]
    private Task TrackOpinionAsync() => ChangeOpinionAsync((id, cancellationToken) => _archive.TrackOpinionAsync(id, cancellationToken));

    [RelayCommand]
    private Task ToggleOpinionPauseAsync() => ChangeOpinionAsync((id, cancellationToken) =>
        _archive.SetOpinionPausedAsync(id, OpinionPaused != true, cancellationToken));

    [RelayCommand]
    private async Task RemoveOpinionAsync()
    {
        var generation = _reportGeneration;
        var confirmed = await _dialogService.ShowConfirmationAsync("删除追踪观点",
            "将删除追踪记录，原始报告和分析信号仍保留。", accept: "删除追踪", destructive: true);
        if (confirmed && generation == _reportGeneration)
            await ChangeOpinionAsync((id, cancellationToken) => _archive.RemoveOpinionTrackingAsync(id, cancellationToken));
    }

    private async Task ChangeOpinionAsync(Func<long, CancellationToken, Task<bool>> change)
    {
        if (ActiveReportId is not { } id)
            return;

        var generation = _reportGeneration;
        await GlobalExceptionHandler.SafeExecuteAsync(async () =>
        {
            await change(id, CancellationToken.None);
            var paused = await _archive.GetOpinionPausedAsync(id);
            if (_disposed || generation != _reportGeneration)
                return;

            OpinionPaused = paused;
            if (IsOpinionHistoryVisible)
                await OpinionHistory.RefreshAsync();
        }, operationName: "更新观点追踪", logger: Logger);
    }

    [RelayCommand]
    private async Task OpenSignalReviewAsync()
    {
        if (ActiveReportId is not { } id)
            return;

        var generation = _reportGeneration;
        IsSignalReviewVisible = true;
        IsLoadingSignalReview = true;
        SignalReviewMessage = null;
        try
        {
            var reviews = await _trackRecordService.ReviewOpinionAsync(id);
            if (_disposed || generation != _reportGeneration)
                return;

            SignalReviews = reviews.Select(review => new SignalReviewRow(review)).ToList();
            SignalReviewMessage = reviews.Count == 0 ? "这份归档没有可读取的信号快照。" : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_disposed || generation != _reportGeneration)
                return;

            Logger?.LogWarning(ex, "读取归档信号复盘失败");
            SignalReviewMessage = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "读取信号复盘");
        }
        finally
        {
            if (generation == _reportGeneration)
                IsLoadingSignalReview = false;
        }
    }

    [RelayCommand]
    private void CloseSignalReview() => IsSignalReviewVisible = false;
}
