using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Agents.MarketAnalysis;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.TokenManagement;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.AdaptiveCards;
using MarketAssistant.Services.Archive;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Export;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Navigation;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 代理分析页面视图模型
/// </summary>
public partial class AgentAnalysisViewModel : ViewModelBase, INavigationAware<AssetNavigationParameter>, IDisposable
{
    public override string Title => MarketContext?.CurrentMarket switch
    {
        MarketType.Crypto => "AI虚拟币分析",
        _ => "AI股票分析"
    };

    private readonly AnalysisOrchestrationService _orchestrationService;
    private readonly TrackRecordService _trackRecordService;

    /// <summary>导出长图时把各分析师的结论解析成与聊天侧栏同一套卡片。</summary>
    private readonly AdaptiveCardConverter _adaptiveCardConverter;

    [ObservableProperty]
    private string _stockCode = "";

    /// <summary>
    /// 当前标的名称（导航参数带入）。报告只归档代码，名称在此持有并回填到报告头部；
    /// 为空时由 <see cref="ResolveAssetNameAsync"/> 回退到资产信息服务查询。
    /// </summary>
    private string _assetName = string.Empty;

    /// <summary>进度卡副标题：「名称 · 代码」；导航参数没带名称（如告警历史跳转）时只显示代码。</summary>
    public string AnalysisSubjectText => string.IsNullOrEmpty(_assetName)
        ? CryptoAssetRef.ToDisplayCode(StockCode)
        : $"{_assetName} · {CryptoAssetRef.ToDisplayCode(StockCode)}";

    [ObservableProperty]
    private bool _isAnalysisInProgress;

    [ObservableProperty]
    private string _analysisStage = "等待开始分析";

    [ObservableProperty]
    private int _analysisProgressPercent;

    [ObservableProperty]
    private string _failedAnalystsInfo = string.Empty;

    /// <summary>
    /// 当前流程阶段（步骤条高亮）
    /// </summary>
    [ObservableProperty]
    private AnalysisPhase _analysisPhase = AnalysisPhase.Preparing;

    /// <summary>
    /// 各分析师的运行状态行（逐位展示，运行中带实时耗时）
    /// </summary>
    public ObservableCollection<AnalystRunItemViewModel> AnalystRunItems { get; } = [];

    /// <summary>
    /// 平滑百分比插值计时器：目标百分比由完成事件驱动（阶梯式），
    /// 计时器按固定步长逼近目标值，避免 0→50→100 的跳变观感
    /// </summary>
    private readonly DispatcherTimer _progressSmoothTimer;
    private double _smoothedPercent;
    private double _targetPercent;
    private const double SmoothStepSize = 2.0;
    private static readonly TimeSpan SmoothTickInterval = TimeSpan.FromMilliseconds(30);

    /// <summary>
    /// 当前会话是否已有可展示的分析报告（成功产出或加载历史报告后为 true）
    /// </summary>
    [ObservableProperty]
    private bool _hasActiveReport;

    /// <summary>
    /// 分析未完成（失败或取消）时展示给用户的提示信息
    /// </summary>
    [ObservableProperty]
    private string _analysisFailureMessage = string.Empty;

    /// <summary>
    /// 本次分析的 Token 用量摘要（如"本次共调用 9 次模型 / 128.4k tokens"），无统计时为空
    /// </summary>
    [ObservableProperty]
    private string _usageSummaryText = string.Empty;

    /// <summary>
    /// 本次分析的 Token 用量明细（输入/输出分别展示），无统计时为空
    /// </summary>
    [ObservableProperty]
    private string _usageDetailText = string.Empty;

    /// <summary>
    /// 是否统计到 Token 用量
    /// </summary>
    [ObservableProperty]
    private bool _hasUsage;

    /// <summary>
    /// 用量中是否包含本地估算值（此时数值不精确）
    /// </summary>
    [ObservableProperty]
    private bool _usageIsEstimated;

    [ObservableProperty]
    private AnalysisReportViewModel _analysisReportViewModel;

    [ObservableProperty]
    private bool _isChatSidebarVisible;

    /// <summary>
    /// 报告区的空/失败/就绪状态：分析中或有报告时交由内容区呈现，否则区分为空态与失败态。
    /// </summary>
    public LoadState ReportOverlayState =>
        IsBusy || HasActiveReport
            ? LoadState.Idle
            : string.IsNullOrWhiteSpace(AnalysisFailureMessage) ? LoadState.Empty : LoadState.Failed;

    /// <summary>
    /// 报告区提示正文：未分析时引导发起分析，失败/取消时展示原因。
    /// </summary>
    public string ReportOverlayMessage => string.IsNullOrWhiteSpace(AnalysisFailureMessage)
        ? "请从资产详情页发起 AI 分析，分析结果将在此展示"
        : AnalysisFailureMessage;

    partial void OnHasActiveReportChanged(bool value) => NotifyReportOverlayChanged();

    partial void OnAnalysisFailureMessageChanged(string value) => NotifyReportOverlayChanged();

    protected override void OnBusyChanged() => NotifyReportOverlayChanged();

    private void NotifyReportOverlayChanged()
    {
        OnPropertyChanged(nameof(ReportOverlayState));
        OnPropertyChanged(nameof(ReportOverlayMessage));
    }

    public ICommand ToggleChatSidebarCommand { get; private set; }
    public ICommand CancelAnalysisCommand { get; private set; }
    public IAsyncRelayCommand RetryAnalysisCommand { get; private set; }

    private MarketAnalysisReport? _lastReport;
    private IStorageProvider? _storageProvider;
    private CancellationTokenSource? _analysisCts;
    private Guid? _activeAnalysisRunId;

    /// <summary>
    /// 供 View 在 AttachedToVisualTree 时注入
    /// </summary>
    public void SetStorageProvider(IStorageProvider? storageProvider) => _storageProvider = storageProvider;

    /// <summary>
    /// 报告是否可导出
    /// </summary>
    [ObservableProperty]
    private bool _canExportReport;

    public ObservableCollection<ReportSummary> ReportHistory { get; } = [];

    [ObservableProperty]
    private bool _hasReportHistory;

    private ChatSidebarViewModel? _chatSidebarViewModel;
    /// <summary>
    /// 聊天侧边栏 ViewModel 引用（用于数据同步）
    /// </summary>
    public ChatSidebarViewModel? ChatSidebarViewModel
    {
        get => _chatSidebarViewModel;
        set
        {
            if (_chatSidebarViewModel != null)
            {
                _chatSidebarViewModel.PropertyChanged -= OnChatSidebarPropertyChanged;
            }

            SetProperty(ref _chatSidebarViewModel, value);

            if (_chatSidebarViewModel != null)
            {
                _chatSidebarViewModel.PropertyChanged += OnChatSidebarPropertyChanged;
            }

            OnPropertyChanged(nameof(ChatMessages));
            OnPropertyChanged(nameof(UserInput));
            OnPropertyChanged(nameof(SendMessageCommand));
        }
    }

    private readonly ObservableCollection<ChatMessageAdapter> _emptyChatMessages = [];
    public ObservableCollection<ChatMessageAdapter> ChatMessages => ChatSidebarViewModel?.ChatMessages ?? _emptyChatMessages;

    public string UserInput
    {
        get => ChatSidebarViewModel?.UserInput ?? string.Empty;
        set
        {
            if (ChatSidebarViewModel != null)
            {
                ChatSidebarViewModel.UserInput = value;
                OnPropertyChanged();
            }
        }
    }

    private static readonly ICommand _noopCommand = new RelayCommand(() => { });
    public ICommand SendMessageCommand => ChatSidebarViewModel?.SendMessageCommand ?? _noopCommand;

    public AgentAnalysisViewModel(
        AnalysisOrchestrationService orchestrationService,
        AnalysisReportViewModel analysisReportViewModel,
        ChatSidebarViewModel chatSidebarViewModel,
        AdaptiveCardConverter adaptiveCardConverter,
        MarketContext marketContext,
        TrackRecordService trackRecordService,
        ReportArchiveService archive,
        IDialogService dialogService,
        ILogger<AgentAnalysisViewModel> logger) : base(logger)
    {
        _orchestrationService = orchestrationService;
        _trackRecordService = trackRecordService;
        _archive = archive;
        _dialogService = dialogService;
        OpinionHistory = new OpinionHistoryViewModel(archive, logger);
        _analysisReportViewModel = analysisReportViewModel;
        _adaptiveCardConverter = adaptiveCardConverter;

        _progressSmoothTimer = new DispatcherTimer(SmoothTickInterval, DispatcherPriority.Background, OnProgressSmoothTimerTick);
        _progressSmoothTimer.Stop();

        SubscribeToMarketChanges(marketContext);

        ChatSidebarViewModel = chatSidebarViewModel;
        ChatSidebarViewModel.InitializeEmpty();

        SubscribeToEvents();
        ToggleChatSidebarCommand = new RelayCommand(ToggleChatSidebar);
        CancelAnalysisCommand = new RelayCommand(CancelAnalysis);
        RetryAnalysisCommand = new AsyncRelayCommand(LoadAnalysisDataAsync);
        ExportReportCommand = new AsyncRelayCommand(ExportReportAsync);
        LoadHistoryReportCommand = new AsyncRelayCommand<ReportSummary>(LoadHistoryReportAsync);
    }

    public ICommand ExportReportCommand { get; }
    public ICommand LoadHistoryReportCommand { get; }

    private void SubscribeToEvents()
    {
        _orchestrationService.ProgressChanged += OnAnalysisProgressChanged;
    }

    /// <summary>
    /// 处理 ChatSidebarViewModel 的属性变更
    /// </summary>
    private void OnChatSidebarPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatSidebarViewModel.UserInput):
                OnPropertyChanged(nameof(UserInput));
                break;
            case nameof(ChatSidebarViewModel.ChatMessages):
                OnPropertyChanged(nameof(ChatMessages));
                break;
        }
    }

    private void OnAnalysisProgressChanged(object? sender, AnalysisProgressEventArgs e)
    {
        if (_activeAnalysisRunId != e.RunId ||
            !string.Equals(StockCode, e.AssetSymbol, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsAnalysisInProgress = e.IsInProgress;
            AnalysisStage = e.StageDescription;

            if (e.FailedAnalysts.Count > 0)
            {
                FailedAnalystsInfo = $"部分分析师失败: {string.Join(", ", e.FailedAnalysts)}";
            }

            // 终态事件（完成/失败/取消）均携带分析师快照，行条目由快照直接定格
            if (e.Analysts.Count > 0)
            {
                AnalysisPhase = e.Phase;
                SyncAnalystRunItems(e.Analysts);
            }

            UpdateTargetPercent(e);

            if (!_progressSmoothTimer.IsEnabled)
            {
                _progressSmoothTimer.Start();
            }
        });
    }

    /// <summary>
    /// 将最新快照同步到逐分析师状态行：按显示名增量更新，保持行顺序稳定，避免整体重建闪烁
    /// </summary>
    private void SyncAnalystRunItems(IReadOnlyList<AnalystRunSnapshot> snapshots)
    {
        var existing = AnalystRunItems.ToDictionary(i => i.DisplayName, i => i);
        foreach (var snapshot in snapshots)
        {
            if (existing.TryGetValue(snapshot.DisplayName, out var item))
            {
                item.UpdateFrom(snapshot);
            }
            else
            {
                AnalystRunItems.Add(AnalystRunItemViewModel.From(snapshot));
            }
        }
    }

    /// <summary>
    /// 根据进度事件计算目标百分比：
    /// 分析阶段对运行中的分析师按耗时折算部分完成度，使百分比持续平滑推进而非停在整档
    /// </summary>
    private void UpdateTargetPercent(AnalysisProgressEventArgs e)
    {
        if (!e.IsInProgress)
        {
            _targetPercent = 100;
            return;
        }

        _targetPercent = e.Phase switch
        {
            AnalysisPhase.Preparing => 3,
            AnalysisPhase.Analyzing when e.Analysts.Count > 0 => 5 + Math.Clamp(
                e.Analysts.Sum(a => a.Status switch
                {
                    AnalystRunStatus.Completed or AnalystRunStatus.Failed => 1.0,
                    AnalystRunStatus.Running => EstimateRunningCredit(a.Elapsed.TotalSeconds),
                    _ => 0.0
                }) / e.Analysts.Count * 80.0, 0, 80),
            AnalysisPhase.Reporting => 95,
            AnalysisPhase.Completed => 100,
            _ => _targetPercent
        };
    }

    /// <summary>
    /// 运行中分析师的完成度估算：前 60 秒线性增长至 70%，之后渐近逼近 90%
    /// </summary>
    private static double EstimateRunningCredit(double elapsedSeconds)
        => elapsedSeconds <= 60
            ? elapsedSeconds / 60 * 0.7
            : 0.7 + (1 - Math.Exp(-(elapsedSeconds - 60) / 120)) * 0.2;

    /// <summary>
    /// 平滑百分比插值：按固定步长逼近目标值，同时刷新运行中分析师的实时耗时
    /// </summary>
    private void OnProgressSmoothTimerTick(object? sender, EventArgs e)
    {
        var hasRunning = false;
        foreach (var item in AnalystRunItems)
        {
            if (item.Status == AnalystRunStatus.Running)
            {
                item.RefreshElapsed();
                hasRunning = true;
            }
        }

        if (hasRunning && AnalysisProgressPercent < 100)
        {
            RecomputeTargetPercentFromItems();
        }

        var delta = _targetPercent - _smoothedPercent;
        if (Math.Abs(delta) > 0.01)
        {
            _smoothedPercent += Math.Clamp(delta, -SmoothStepSize, SmoothStepSize);
        }

        var rounded = (int)Math.Round(Math.Clamp(_smoothedPercent, 0, 100));
        if (rounded != AnalysisProgressPercent)
        {
            AnalysisProgressPercent = rounded;
        }

        if (!IsAnalysisInProgress && !hasRunning && Math.Abs(_targetPercent - _smoothedPercent) <= 0.01)
        {
            _progressSmoothTimer.Stop();
        }
    }
    /// <summary>
    /// 分析执行中：按运行中分析师的实时耗时持续重算目标百分比，
    /// 使两位分析师进度事件之间的空闲期百分比仍平滑推进，而非长时间停滞。
    /// 仅在存在运行中条目时生效，避免覆盖阶段事件给出的目标值（报告 95%）
    /// </summary>
    private void RecomputeTargetPercentFromItems()
    {
        var hasRunning = false;
        var credit = 0.0;
        foreach (var item in AnalystRunItems)
        {
            if (item.Status == AnalystRunStatus.Pending)
                continue;

            if (item.Status == AnalystRunStatus.Running)
            {
                hasRunning = true;
                credit += EstimateRunningCredit(item.CurrentElapsed.TotalSeconds);
            }
            else
            {
                credit += 1.0;
            }
        }

        if (hasRunning)
        {
            _targetPercent = 5 + Math.Clamp(credit / AnalystRunItems.Count * 80.0, 0, 80);
        }
    }
    /// <summary>
    /// 重置进度展示状态（新一次分析开始或市场切换时调用）
    /// </summary>
    /// <summary>
    /// 将报告携带的 Token 用量同步到进度面板与报告页；报告无用量时清空展示
    /// </summary>
    private void ApplyTokenUsage(AnalysisTokenUsage? usage)
    {
        HasUsage = usage is { HasValue: true };
        UsageSummaryText = TokenUsageFormatter.FormatSummary(usage);
        UsageDetailText = TokenUsageFormatter.FormatDetail(usage);
        UsageIsEstimated = usage?.IsEstimated == true;
    }

    /// <summary>
    /// 解析标的名称：导航参数已带名称时直接复用，否则回退到当前市场的资产信息服务查询。
    /// 名称只是报告头部的展示信息，取不到时留空（不阻断报告展示，与最近查看的行情补全同口径）。
    /// </summary>
    private async Task<string> ResolveAssetNameAsync(string assetCode)
    {
        if (!string.IsNullOrWhiteSpace(_assetName))
            return _assetName;

        if (MarketContext == null)
            return string.Empty;

        try
        {
            var info = await MarketContext.GetService<IAssetInfoService>().GetAssetInfoAsync(assetCode);
            return info.Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "补全标的名称失败: {AssetCode}", assetCode);
            return string.Empty;
        }
    }

    /// <summary>
    /// 在报告页补一句该标的综合评级的历史战绩，仅虚拟币（A 股目前不做检验）。战绩只是报告的辅助信息：
    /// 读取失败时只在这一行说明原因，不影响报告展示；用户在读取期间切换了报告或市场时丢弃结果。
    /// </summary>
    private async Task ShowTrackRecordAsync(MarketAnalysisReport report)
    {
        if (report.MarketType != MarketType.Crypto || CryptoAssetRef.IsChainToken(report.AssetSymbol))
            return;

        string text;
        try
        {
            var record = await _trackRecordService.GetSymbolRecordAsync(report.AssetSymbol);
            if (record is null)
                return;

            text = record.SymbolSentence;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "加载历史战绩失败: {AssetCode}", report.AssetSymbol);
            text = $"历史战绩暂时无法读取：{ErrorMessageMapper.GetUserFriendlyMessage(ex)}";
        }

        if (_disposed || !ReferenceEquals(_lastReport, report))
            return;

        AnalysisReportViewModel.TrackRecordText = text;
    }

    private void ResetProgressDisplay()
    {
        _smoothedPercent = 0;
        _targetPercent = 0;
        _progressSmoothTimer.Stop();
        AnalysisProgressPercent = 0;
        AnalysisPhase = AnalysisPhase.Preparing;
        FailedAnalystsInfo = string.Empty;
        AnalystRunItems.Clear();
        ApplyTokenUsage(null);
    }

    private void CancelAnalysis()
    {
        _analysisCts?.Cancel();
        Logger?.LogInformation("用户取消了分析任务");
    }

    /// <summary>
    /// 加载分析数据。
    /// 成功产出报告后才切换到报告视图；失败或取消时停留在"分析未完成"状态，
    /// 不再弹出全局错误框并落入空白的报告页。
    /// </summary>
    public async Task LoadAnalysisDataAsync()
    {
        if (string.IsNullOrEmpty(StockCode))
            return;

        IsBusy = true;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ResetProgressDisplay();
                AnalysisStage = "准备开始...";
                HasActiveReport = false;
                ClearOpinion();
                AnalysisFailureMessage = string.Empty;
            });

            await RefreshHistoryAsync(StockCode);

            // 只取消上一个在飞分析，不 Dispose（其令牌仍被持有）
            _analysisCts?.Cancel();
            _analysisCts = new CancellationTokenSource();
            var runId = Guid.NewGuid();
            _activeAnalysisRunId = runId;
            var assetCode = StockCode;

            var result = await _orchestrationService.AnalyzeAsync(
                assetCode,
                runId,
                _analysisCts.Token);
            if (_disposed || runId != _activeAnalysisRunId)
                return;

            var report = result.Report;

            _lastReport = report;
            CanExportReport = true;
            HasActiveReport = true;
            ApplyTokenUsage(report.Usage);

            if (!result.FromCache)
                await RefreshHistoryAsync(StockCode);

            if (_disposed || runId != _activeAnalysisRunId)
                return;

            var assetName = await ResolveAssetNameAsync(report.AssetSymbol);

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_disposed || runId != _activeAnalysisRunId)
                    return;

                AnalysisReportViewModel.UpdateWithReport(report);
                AnalysisReportViewModel.AssetName = assetName;
                _ = ShowTrackRecordAsync(report);
                _ = PrepareOpinionAsync(report);
                if (ChatSidebarViewModel != null)
                {
                    await ChatSidebarViewModel.InitializeWithAnalysisHistory(StockCode, report.AnalystMessages);
                }
            });
        }
        catch (OperationCanceledException)
        {
            Logger?.LogInformation("资产 {StockCode} 的分析已取消", StockCode);
            AnalysisFailureMessage = "分析已取消，可点击下方按钮重新发起分析";
        }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "执行 '资产分析' 时发生错误");
            AnalysisFailureMessage = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "资产分析");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 切换聊天侧边栏显示状态
    /// </summary>
    private void ToggleChatSidebar()
    {
        IsChatSidebarVisible = !IsChatSidebarVisible;
    }

    /// <summary>
    /// 导出分析报告为 Markdown 文件
    /// </summary>
    private async Task ExportReportAsync()
    {
        if (_lastReport == null || _storageProvider == null)
            return;

        var file = await _storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出分析报告",
            SuggestedFileName = BuildReportFileName(),
            FileTypeChoices =
            [
                new FilePickerFileType("Markdown") { Patterns = ["*.md"] },
            ],
            DefaultExtension = "md"
        });

        if (file == null) return;

        var markdown = MarkdownReportExporter.Export(_lastReport);
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new System.IO.StreamWriter(stream, System.Text.Encoding.UTF8);
        await writer.WriteAsync(markdown);

        Logger?.LogInformation("分析报告已导出: {Path}", file.Name);
    }

    /// <summary>
    /// 导出报告长图（PNG）：页面同一份完整报告加关键指标、各分析师详情附录，离屏渲染，与 PDF 视觉一致。
    /// </summary>
    [RelayCommand]
    private async Task ExportShareImageAsync()
    {
        if (_lastReport == null || _storageProvider == null)
            return;

        var file = await _storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出分享图",
            SuggestedFileName = BuildReportFileName(),
            FileTypeChoices =
            [
                new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] },
            ],
            DefaultExtension = "png"
        });

        if (file == null) return;

        // 先渲染再打开目标文件：渲染失败时不会留下 0 字节文件
        var bytes = ReportImageRenderer.RenderToPngBytes(_lastReport, AnalysisReportViewModel.AssetName, _adaptiveCardConverter);
        await using var stream = await file.OpenWriteAsync();
        await stream.WriteAsync(bytes);

        Logger?.LogInformation("分享图已导出: {Path}", file.Name);
    }

    /// <summary>
    /// 导出报告 PDF（A4 分页，内容与分享图一致）。
    /// </summary>
    [RelayCommand]
    private async Task ExportPdfAsync()
    {
        if (_lastReport == null || _storageProvider == null)
            return;

        var file = await _storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出 PDF",
            SuggestedFileName = BuildReportFileName(),
            FileTypeChoices =
            [
                new FilePickerFileType("PDF 文档") { Patterns = ["*.pdf"] },
            ],
            DefaultExtension = "pdf"
        });

        if (file == null) return;

        // SaveFilePicker 返回的流需先释放再交由 SkiaSharp 以文件路径写入，避免文件占用
        await using (var warmup = await file.OpenWriteAsync())
        {
            await warmup.FlushAsync();
        }

        var localPath = file.TryGetLocalPath() ?? file.Name;
        ReportImageRenderer.SavePdf(_lastReport, AnalysisReportViewModel.AssetName, _adaptiveCardConverter, localPath);

        Logger?.LogInformation("PDF 已导出: {Path}", localPath);
    }

    /// <summary>三种导出共用的建议文件名（不含扩展名）；链上代币键含冒号，换成文件名安全形式。</summary>
    private string BuildReportFileName()
    {
        var symbol = _lastReport!.AssetSymbol;
        var fileSafeSymbol = CryptoAssetRef.IsChainToken(symbol) ? CryptoAssetRef.Parse(symbol).FileSafeKey : symbol;
        return $"{fileSafeSymbol}_分析报告_{_lastReport.CreatedAt.ToLocalTime():yyyyMMdd}";
    }

    public void OnNavigatedTo(AssetNavigationParameter parameter, bool isReactivation)
    {
        if (parameter is OpinionNavigationParameter opinion)
        {
            if (!isReactivation && opinion.MarketType == MarketContext?.CurrentMarket)
                _ = OpenOpinionFromHomeAsync(opinion.Report);
            return;
        }

        if (parameter.MarketType.HasValue && parameter.MarketType != MarketContext?.CurrentMarket)
            return;

        if (!string.IsNullOrEmpty(parameter.Code))
        {
            StockCode = parameter.Code;
            // 报告只归档代码，名称从导航参数带入；告警历史跳转时参数名称为空，
            // 届时由 ResolveAssetNameAsync 在出报告后回查补全
            _assetName = parameter.Name;
            OnPropertyChanged(nameof(AnalysisSubjectText));
            Logger?.LogInformation("导航到 AI 分析页面，资产代码: {Code}，重新激活: {IsReactivation}", StockCode, isReactivation);
            // GoBack 重新激活时不重复启动分析，避免重复请求
            if (!isReactivation)
            {
                _ = LoadAnalysisDataAsync();
            }
        }
        else
        {
            Logger?.LogInformation("导航到 AI 分析页面，但未提供资产代码");
        }
    }

    public void OnNavigatedFrom()
    {
        _analysisCts?.Cancel();
        _progressSmoothTimer.Stop();
        _activeAnalysisRunId = null;
        IsChatSidebarVisible = false;
    }

    private async Task RefreshHistoryAsync(string assetCode)
    {
        var market = MarketContext?.CurrentMarket;
        var summaries = await _archive.GetSummariesAsync(assetCode, marketType: market);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || market != MarketContext?.CurrentMarket || assetCode != StockCode)
                return;

            ReportHistory.Clear();
            foreach (var s in summaries)
                ReportHistory.Add(s);
            HasReportHistory = ReportHistory.Count > 0;
        });
    }

    private bool _disposed;

    protected override void OnMarketChanged(MarketType newMarket)
    {
        // 事件来自单例 MarketContext，Dispose 后不得再触发（重置 UI 状态/启动加载）
        if (_disposed)
            return;

        // 取消进行中的分析任务，避免旧市场的分析结果污染新市场；
        // 只取消不 Dispose：在飞分析仍持有旧令牌
        _analysisCts?.Cancel();
        _analysisCts = null;
        _activeAnalysisRunId = null;
        _lastReport = null;
        _assetName = string.Empty;
        ClearOpinion();
        OpinionHistory.Reset(newMarket);
        IsOpinionHistoryVisible = false;
        ReportHistory.Clear();
        HasReportHistory = false;

        // 重置分析状态
        IsAnalysisInProgress = false;
        AnalysisStage = "等待开始分析";
        ResetProgressDisplay();
        CanExportReport = false;
        HasActiveReport = false;
        AnalysisFailureMessage = string.Empty;

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AnalysisSubjectText));
    }

    public void Dispose()
    {
        _disposed = true;
        OpinionHistory.Reset(null);
        _progressSmoothTimer.Stop();
        _progressSmoothTimer.Tick -= OnProgressSmoothTimerTick;
        _orchestrationService.ProgressChanged -= OnAnalysisProgressChanged;
        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _activeAnalysisRunId = null;

        if (MarketContext != null)
            UnsubscribeFromMarketChanges(MarketContext);

        if (_chatSidebarViewModel != null)
        {
            _chatSidebarViewModel.PropertyChanged -= OnChatSidebarPropertyChanged;
            _chatSidebarViewModel.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// 进度面板中的单个分析师状态行视图模型。
/// </summary>
public partial class AnalystRunItemViewModel : ObservableObject
{
    private long _runningStartedTimestamp;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private AnalystRunStatus _status = AnalystRunStatus.Pending;

    [ObservableProperty]
    private string _elapsedText = "--:--";

    /// <summary>该分析师的 Token 用量文本（紧凑计数），未统计时为空</summary>
    [ObservableProperty]
    private string _tokensText = string.Empty;

    /// <summary>是否统计到该分析师的 Token 用量</summary>
    [ObservableProperty]
    private bool _hasTokenUsage;

    public bool IsCompleted => Status == AnalystRunStatus.Completed;

    public bool IsFailed => Status == AnalystRunStatus.Failed;

    public bool IsRunning => Status == AnalystRunStatus.Running;

    /// <summary>等待执行的灰色静默点</summary>
    public bool IsPending => Status == AnalystRunStatus.Pending;

    /// <summary>状态文字：圆点之外再给文字，状态不只靠颜色传达</summary>
    public string StatusText => Status switch
    {
        AnalystRunStatus.Running => "运行中",
        AnalystRunStatus.Completed => "完成",
        AnalystRunStatus.Failed => "失败",
        _ => "等待",
    };

    public static AnalystRunItemViewModel From(AnalystRunSnapshot snapshot)
    {
        var item = new AnalystRunItemViewModel { DisplayName = snapshot.DisplayName };
        item.ApplySnapshot(snapshot);
        return item;
    }

    /// <summary>
    /// 用最新快照增量更新本行；从运行态转为终态时定格耗时
    /// </summary>
    public void UpdateFrom(AnalystRunSnapshot snapshot)
    {
        ApplySnapshot(snapshot);
    }

    /// <summary>
    /// 计时器驱动：刷新运行中条目的实时耗时显示
    /// </summary>
    public void RefreshElapsed()
    {
        if (Status != AnalystRunStatus.Running)
            return;

        ElapsedText = FormatElapsed(Stopwatch.GetElapsedTime(_runningStartedTimestamp));
    }

    /// <summary>当前实时耗时（运行中取本地 Stopwatch；仅供进度预估消费运行中条目）</summary>
    public TimeSpan CurrentElapsed => Status == AnalystRunStatus.Running
        ? Stopwatch.GetElapsedTime(_runningStartedTimestamp)
        : TimeSpan.Zero;

    private void ApplySnapshot(AnalystRunSnapshot snapshot)
    {
        Status = snapshot.Status;
        if (snapshot.Status == AnalystRunStatus.Running && _runningStartedTimestamp == 0)
        {
            // 运行起点只记录一次：无论经 UpdateFrom 还是 From 首见 Running 快照都确保有起点，
            // 避免 Stopwatch.GetElapsedTime(0) 把进程运行时长误算为耗时
            _runningStartedTimestamp = Stopwatch.GetTimestamp();
        }
        if (snapshot.Status == AnalystRunStatus.Running)
        {
            ElapsedText = FormatElapsed(Stopwatch.GetElapsedTime(_runningStartedTimestamp));
        }
        else
        {
            // 终态耗时以工作流快照为准；从未运行过的条目（如取消时仍 Pending）保持 --:--
            ElapsedText = snapshot.Elapsed > TimeSpan.Zero
                ? FormatElapsed(snapshot.Elapsed)
                : "--:--";
        }

        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(StatusText));

        HasTokenUsage = snapshot.HasTokenUsage;
        TokensText = snapshot.HasTokenUsage
            ? TokenUsageFormatter.FormatCount(snapshot.TotalTokens)
            : string.Empty;
    }

    /// <summary>
    /// 耗时格式化为 mm:ss（金融终端风格等宽字体展示）
    /// </summary>
    private static string FormatElapsed(TimeSpan elapsed)
    {
        var totalSeconds = (int)elapsed.TotalSeconds;
        return $"{totalSeconds / 60:D2}:{totalSeconds % 60:D2}";
    }
}

