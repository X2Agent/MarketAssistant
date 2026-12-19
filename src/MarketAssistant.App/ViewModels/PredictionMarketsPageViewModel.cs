using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Prediction;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

public sealed partial class PredictionMarketsPageViewModel : ViewModelBase
{
    private readonly IPredictionMarketSource _client;
    private readonly PredictionRecordService _recordService;
    private CancellationTokenSource? _searchCancellation;
    private bool _categoriesLoaded;
    private PredictionCategoryRow? _selectedCategory;

    public PredictionMarketsPageViewModel(
        IPredictionMarketSource client,
        PredictionAnalysisService analysisService,
        PredictionRecordService recordService,
        ChatSidebarViewModel chatSidebarViewModel,
        ILogger<PredictionMarketsPageViewModel> logger,
        ILogger<PredictionEventDetailViewModel> detailLogger) : base(logger)
    {
        _client = client;
        _recordService = recordService;
        Detail = new PredictionEventDetailViewModel(client, analysisService, recordService, detailLogger);
        ChatSidebarViewModel = chatSidebarViewModel;
        ChatSidebarViewModel.InitializeEmpty();
        ToggleChatSidebarCommand = new RelayCommand(() => IsChatSidebarVisible = !IsChatSidebarVisible);
        EmptyMessage = "没有找到匹配的未结算事件，可更换关键词后重试";
        SetRetryCommand(() => ReloadAsync());
        Detail.PropertyChanged += OnDetailPropertyChanged;
        _ = ReloadAsync();
    }

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _isChatSidebarVisible;

    public ObservableCollection<PredictionEventRow> Events { get; } = [];

    public ObservableCollection<PredictionCategoryRow> Categories { get; } = [];

    public bool HasCategories => Categories.Count > 1;

    public PredictionEventDetailViewModel Detail { get; }

    public ChatSidebarViewModel ChatSidebarViewModel { get; }

    public IRelayCommand ToggleChatSidebarCommand { get; }

    public string SourceSubtitle => "Polymarket 公共只读数据 · 概率为 0–1，不代表资产价格";

    /// <summary>当前视图下可直接发出的追问，省去用户复述事件与市场标识。</summary>
    public IReadOnlyList<string> QuickQuestions => Detail.SelectedOutcome is null
        ? []
        :
        [
            $"为什么「{Detail.SelectedOutcome.Name}」当前只有 {Detail.SelectedOutcomeProbabilityText}？",
            "这个市场的结算规则有歧义吗？",
            $"最近 {Detail.HistoryDays} 天概率变化说明了什么？"
        ];

    public bool HasQuickQuestions => QuickQuestions.Count > 0;

    /// <summary>历史判断的战绩汇总；每次加载事件列表时先核对到期的待核对记录。</summary>
    [ObservableProperty]
    private PredictionRecordSummary? _recordSummary;

    public bool HasRecordHistory => RecordSummary?.HasRecords == true;

    partial void OnRecordSummaryChanged(PredictionRecordSummary? value) => OnPropertyChanged(nameof(HasRecordHistory));

    [RelayCommand]
    private Task SearchEventsAsync() => ReloadAsync();

    [RelayCommand]
    private async Task SelectCategoryAsync(PredictionCategoryRow? category)
    {
        if (category is null || ReferenceEquals(category, _selectedCategory))
            return;

        foreach (var row in Categories)
            row.IsSelected = ReferenceEquals(row, category);
        _selectedCategory = category;
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var query = SearchQuery.Trim();
        var category = _selectedCategory;
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _searchCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();

        await LoadAsync(async cancellationToken =>
        {
            if (!_categoriesLoaded)
            {
                var categories = await _client.GetCategoriesAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ReplaceCategories(categories.Data);
                _categoriesLoaded = true;
            }

            // 数据到达后再替换旧列表：刷新期间列表保持可见，提前清空会闪出一片空白
            var result = await _client.SearchEventsAsync(
                string.IsNullOrWhiteSpace(query) ? null : query,
                category?.Slug,
                includeClosed: false,
                limit: 20,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Events.Clear();
            foreach (var item in result.Data)
                Events.Add(new PredictionEventRow(item));
            EmptyMessage = category is null
                ? "没有找到匹配的未结算事件，可更换关键词后重试"
                : $"「{category.Label}」分类下没有找到匹配的未结算事件，可切换分类或更换关键词后重试";
            RecordSummary = await _recordService.GetSummaryAsync(DateTimeOffset.UtcNow, cancellationToken);
            return Events.Count > 0;
        }, "搜索预测事件", cancellation.Token);
    }

    private void ReplaceCategories(IReadOnlyList<PredictionTag> tags)
    {
        Categories.Clear();
        var all = new PredictionCategoryRow("全部", null) { IsSelected = true };
        Categories.Add(all);
        _selectedCategory = all;
        foreach (var tag in tags)
            Categories.Add(new PredictionCategoryRow(tag.Label, tag.Slug));
        OnPropertyChanged(nameof(HasCategories));
    }

    [RelayCommand]
    private async Task OpenEventAsync(PredictionEventRow? row)
    {
        if (row is null)
            return;

        await Detail.LoadAsync(row.Event);
    }

    /// <summary>打开助手并直接发出预设问题。</summary>
    [RelayCommand]
    private async Task AskQuickQuestionAsync(string? question)
    {
        if (string.IsNullOrWhiteSpace(question))
            return;

        IsChatSidebarVisible = true;
        await ChatSidebarViewModel.AskAsync(question);
    }

    private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PredictionEventDetailViewModel.Event)
            or nameof(PredictionEventDetailViewModel.SelectedMarket)
            or nameof(PredictionEventDetailViewModel.SelectedOutcome)
            or nameof(PredictionEventDetailViewModel.HistoryDays)))
        {
            return;
        }

        ChatSidebarViewModel.SetPredictionViewContext(BuildChatContext());
        OnPropertyChanged(nameof(QuickQuestions));
        OnPropertyChanged(nameof(HasQuickQuestions));
    }

    /// <summary>把当前视图的标识与报价摘要交给助手，追问时不必复述 conditionId / tokenId。</summary>
    private string BuildChatContext()
    {
        if (Detail.Event is not { } predictionEvent || Detail.SelectedMarket is not { } market)
            return string.Empty;

        var lines = new List<string>
        {
            $"事件：{predictionEvent.Title}（slug: {predictionEvent.Slug}, id: {predictionEvent.Id}）",
            $"市场问题：{market.Question}",
            $"市场 conditionId：{market.MarketId}",
            $"盘口：best bid {PredictionEventDetailViewModel.FormatProbability(market.Market.BestBid)}"
                + $" / best ask {PredictionEventDetailViewModel.FormatProbability(market.Market.BestAsk)}"
                + $" / 流动性 {PredictionEventRow.FormatMoney(market.Market.Liquidity)}"
        };

        if (Detail.SelectedOutcome is { } outcome)
        {
            lines.Add($"当前选中 outcome：{outcome.Name}（index: {outcome.Index}, tokenId: {outcome.OutcomeId}）");
            lines.Add($"当前概率：{outcome.ProbabilityText}");
        }

        return string.Join("\n", lines);
    }
}
