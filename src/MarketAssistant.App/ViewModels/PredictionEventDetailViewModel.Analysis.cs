using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Analysis;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 事件详情的 AI 侧：单 outcome 决策分析、事件级批量扫描与结算风险预检。
/// 页面上的结果随事件、市场或 outcome 切换而清空；每次分析成功的结论另由 <see cref="PredictionRecordService"/> 记录，供结算后核对。
/// </summary>
public sealed partial class PredictionEventDetailViewModel
{
    [ObservableProperty]
    private bool _isAnalysisLoading;

    [ObservableProperty]
    private PredictionAnalysisResult? _analysisResult;

    [ObservableProperty]
    private string _analysisError = string.Empty;

    [ObservableProperty]
    private bool _isScanLoading;

    [ObservableProperty]
    private PredictionEventScanResult? _scanResult;

    [ObservableProperty]
    private string _scanError = string.Empty;

    public bool HasAnalysisResult => AnalysisResult is not null;

    public bool HasAnalysisError => !string.IsNullOrWhiteSpace(AnalysisError);

    public string AnalysisVerdictText => AnalysisResult?.Verdict switch
    {
        PredictionVerdict.Undervalued => "市场低估",
        PredictionVerdict.Overvalued => "市场高估",
        PredictionVerdict.Fair => "定价合理",
        PredictionVerdict.InsufficientData => "数据不足",
        _ => string.Empty
    };

    public bool IsAnalysisUndervalued => AnalysisResult?.Verdict == PredictionVerdict.Undervalued;
    public bool IsAnalysisOvervalued => AnalysisResult?.Verdict == PredictionVerdict.Overvalued;
    public bool IsAnalysisFair => AnalysisResult?.Verdict == PredictionVerdict.Fair;
    public bool IsAnalysisInsufficient => AnalysisResult?.Verdict == PredictionVerdict.InsufficientData;

    public string AnalysisConfidenceText => AnalysisResult is null
        ? string.Empty
        : $"置信度 {AnalysisResult.ConfidencePercentage:F0}%";

    public string AnalysisMarketProbabilityText => FormatProbability(AnalysisResult?.MarketImpliedProbability);

    public string AnalysisFairProbabilityText => FormatProbability(AnalysisResult?.EstimatedFairProbability);

    public string AnalysisEdgeText
    {
        get
        {
            var edge = AnalysisResult?.Edge;
            if (edge is null && AnalysisResult is { MarketImpliedProbability: { } market } result)
                edge = result.EstimatedFairProbability - market;
            return FormatEdge(edge);
        }
    }

    public string AnalysisRecommendation => AnalysisResult?.Recommendation ?? string.Empty;

    public string AnalysisResolutionAssessment => AnalysisResult?.ResolutionAssessment ?? string.Empty;

    public string AnalysisLiquidityAssessment => AnalysisResult?.LiquidityAssessment ?? string.Empty;

    public string AnalysisReasoningSummary => AnalysisResult?.ReasoningSummary ?? string.Empty;

    public IReadOnlyList<string> AnalysisKeyDrivers => AnalysisResult?.KeyDrivers ?? [];

    public IReadOnlyList<string> AnalysisRisks => AnalysisResult?.Risks ?? [];

    public IReadOnlyList<string> AnalysisDataGaps => AnalysisResult?.DataGaps ?? [];

    public bool HasAnalysisDataGaps => AnalysisResult?.DataGaps.Count > 0;

    public bool HasScanResult => ScanResult is { Markets.Count: > 0 };

    public bool HasScanError => !string.IsNullOrWhiteSpace(ScanError);

    public string ScanSummaryText => ScanResult?.Summary ?? string.Empty;

    /// <summary>扫描结果按边际绝对值降序排列，边际最大的市场排在最前。</summary>
    public IReadOnlyList<PredictionScanRow> ScanRows => ScanResult is null
        ? []
        : [.. ScanResult.Markets
            .OrderByDescending(item => Math.Abs(item.Edge ?? 0))
            .Select(item => new PredictionScanRow(item))];

    /// <summary>结算风险预检：只看市场字段，不调用模型。</summary>
    public IReadOnlyList<PredictionRiskRow> RiskRows =>
        Event is { } predictionEvent && SelectedMarket is { } market
            ? [.. PredictionRiskAssessor.Assess(predictionEvent, market.Market, Resolution)
                .Select(item => new PredictionRiskRow(item))]
            : [];

    public bool HasRisks => RiskRows.Count > 0;

    public bool HasNoRisks => Event is not null && SelectedMarket is not null && RiskRows.Count == 0;

    [RelayCommand]
    private async Task AnalyzeOutcomeAsync()
    {
        if (Event is not { } predictionEvent || SelectedMarket is not { } selectedMarket || SelectedOutcome is not { } selectedOutcome)
            return;

        var market = selectedMarket.Market;
        var outcomePrice = market.Outcomes.FirstOrDefault(outcome => outcome.Index == selectedOutcome.Index)?.Price;
        var request = new PredictionAnalysisRequest
        {
            EventId = predictionEvent.Id,
            EventSlug = predictionEvent.Slug,
            EventTitle = predictionEvent.Title,
            EventDescription = predictionEvent.Description,
            ResolutionSource = predictionEvent.ResolutionSource,
            EndDate = predictionEvent.EndDate,
            MarketId = market.MarketId,
            MarketQuestion = market.Question,
            MarketDescription = market.Description,
            OutcomeIndex = selectedOutcome.Index,
            OutcomeName = selectedOutcome.Name,
            OutcomeId = selectedOutcome.OutcomeId,
            OutcomePrice = outcomePrice,
            BestBid = market.BestBid,
            BestAsk = market.BestAsk,
            Spread = market.Spread,
            Liquidity = market.Liquidity
        };

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _analysisCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        var version = ++_analysisVersion;

        AnalysisResult = null;
        AnalysisError = string.Empty;
        IsAnalysisLoading = true;
        try
        {
            var run = await _analysisService.AnalyzeAsync(request, cancellation.Token);
            if (version != _analysisVersion)
                return;

            // 记录不带取消令牌：分析已经完成，切换 outcome 不应让这条结论丢失
            await _recordService.RecordAsync(
                [PredictionDecisionEntry.FromAnalysis(request, run.Result, run)],
                DateTimeOffset.UtcNow);
            AnalysisResult = run.Result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _analysisVersion)
                return;

            AnalysisResult = null;
            AnalysisError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "预测市场 AI 分析");
            Logger?.LogWarning(ex, "预测市场 AI 分析失败: {MarketId} {OutcomeId}", market.MarketId, selectedOutcome.OutcomeId);
        }
        finally
        {
            if (version == _analysisVersion)
                IsAnalysisLoading = false;
        }
    }

    [RelayCommand]
    private async Task ScanEventAsync()
    {
        if (Event is not { } predictionEvent || Markets.Count == 0)
            return;

        var request = new PredictionEventScanRequest
        {
            EventId = predictionEvent.Id,
            EventSlug = predictionEvent.Slug,
            EventTitle = predictionEvent.Title,
            EventDescription = predictionEvent.Description,
            ResolutionSource = predictionEvent.ResolutionSource,
            EndDate = predictionEvent.EndDate,
            Markets = [.. Markets.Select(row =>
            {
                var market = row.Market;
                var outcome = market.Outcomes.FirstOrDefault();
                return new PredictionScanMarketInput
                {
                    MarketId = market.MarketId,
                    MarketQuestion = market.Question,
                    OutcomeIndex = outcome?.Index ?? 0,
                    OutcomeName = outcome?.Name ?? "Outcome 1",
                    OutcomeId = outcome?.OutcomeId ?? string.Empty,
                    OutcomePrice = outcome?.Price,
                    BestBid = market.BestBid,
                    BestAsk = market.BestAsk,
                    Spread = market.Spread,
                    Liquidity = market.Liquidity
                };
            })]
        };

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _scanCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        var version = ++_scanVersion;

        ScanResult = null;
        ScanError = string.Empty;
        IsScanLoading = true;
        try
        {
            var run = await _analysisService.ScanEventAsync(request, cancellation.Token);
            if (version != _scanVersion)
                return;

            var inputs = new Dictionary<string, PredictionScanMarketInput>(StringComparer.Ordinal);
            foreach (var market in request.Markets)
                inputs[market.MarketId] = market;
            await _recordService.RecordAsync(
                [.. run.Result.Markets
                    .Where(item => inputs.ContainsKey(item.MarketId))
                    .Select(item => PredictionDecisionEntry.FromScan(request, inputs[item.MarketId], item, run))],
                DateTimeOffset.UtcNow);
            ScanResult = run.Result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _scanVersion)
                return;

            ScanResult = null;
            ScanError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "预测市场事件扫描");
            Logger?.LogWarning(ex, "预测市场事件扫描失败: {Slug}", predictionEvent.Slug);
        }
        finally
        {
            if (version == _scanVersion)
                IsScanLoading = false;
        }
    }

    partial void OnAnalysisResultChanged(PredictionAnalysisResult? value) => NotifyAnalysisChanged();

    partial void OnAnalysisErrorChanged(string value) => OnPropertyChanged(nameof(HasAnalysisError));

    partial void OnScanResultChanged(PredictionEventScanResult? value) => NotifyScanChanged();

    partial void OnScanErrorChanged(string value) => OnPropertyChanged(nameof(HasScanError));

    private void ResetAnalysisState()
    {
        _analysisVersion++;
        var previous = Interlocked.Exchange(ref _analysisCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
        IsAnalysisLoading = false;
        AnalysisResult = null;
        AnalysisError = string.Empty;
    }

    private void ResetScanState()
    {
        _scanVersion++;
        var previous = Interlocked.Exchange(ref _scanCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
        IsScanLoading = false;
        ScanResult = null;
        ScanError = string.Empty;
    }

    private void NotifyAnalysisChanged()
    {
        OnPropertyChanged(nameof(HasAnalysisResult));
        OnPropertyChanged(nameof(AnalysisVerdictText));
        OnPropertyChanged(nameof(IsAnalysisUndervalued));
        OnPropertyChanged(nameof(IsAnalysisOvervalued));
        OnPropertyChanged(nameof(IsAnalysisFair));
        OnPropertyChanged(nameof(IsAnalysisInsufficient));
        OnPropertyChanged(nameof(AnalysisConfidenceText));
        OnPropertyChanged(nameof(AnalysisMarketProbabilityText));
        OnPropertyChanged(nameof(AnalysisFairProbabilityText));
        OnPropertyChanged(nameof(AnalysisEdgeText));
        OnPropertyChanged(nameof(AnalysisRecommendation));
        OnPropertyChanged(nameof(AnalysisResolutionAssessment));
        OnPropertyChanged(nameof(AnalysisLiquidityAssessment));
        OnPropertyChanged(nameof(AnalysisReasoningSummary));
        OnPropertyChanged(nameof(AnalysisKeyDrivers));
        OnPropertyChanged(nameof(AnalysisRisks));
        OnPropertyChanged(nameof(AnalysisDataGaps));
        OnPropertyChanged(nameof(HasAnalysisDataGaps));
    }

    private void NotifyScanChanged()
    {
        OnPropertyChanged(nameof(HasScanResult));
        OnPropertyChanged(nameof(ScanSummaryText));
        OnPropertyChanged(nameof(ScanRows));
    }

    private void NotifyRiskChanged()
    {
        OnPropertyChanged(nameof(RiskRows));
        OnPropertyChanged(nameof(HasRisks));
        OnPropertyChanged(nameof(HasNoRisks));
    }
}
