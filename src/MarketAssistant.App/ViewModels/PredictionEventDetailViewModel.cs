using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Prediction;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

public sealed partial class PredictionEventDetailViewModel : ViewModelBase
{
    private readonly IPredictionMarketSource _client;
    private readonly PredictionAnalysisService _analysisService;
    private readonly PredictionRecordService _recordService;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _analysisCancellation;
    private CancellationTokenSource? _scanCancellation;
    private CancellationToken _loadToken;
    private int _marketLoadVersion;
    private int _outcomeLoadVersion;
    private int _analysisVersion;
    private int _scanVersion;
    private Task _marketLoadTask = Task.CompletedTask;
    private Task _outcomeLoadTask = Task.CompletedTask;

    public PredictionEventDetailViewModel(
        IPredictionMarketSource client,
        PredictionAnalysisService analysisService,
        PredictionRecordService recordService,
        ILogger<PredictionEventDetailViewModel> logger) : base(logger)
    {
        _client = client;
        _analysisService = analysisService;
        _recordService = recordService;
        SetEmpty("选择左侧事件，查看候选市场、盘口与概率历史");
    }

    [ObservableProperty]
    private PredictionEvent? _event;

    [ObservableProperty]
    private PredictionMarketRow? _selectedMarket;

    [ObservableProperty]
    private PredictionOutcomeRow? _selectedOutcome;

    [ObservableProperty]
    private PredictionOrderBook? _orderBook;

    [ObservableProperty]
    private PredictionPriceHistory? _history;

    [ObservableProperty]
    private PredictionResolution? _resolution;

    [ObservableProperty]
    private string _orderBookError = string.Empty;

    [ObservableProperty]
    private string _historyError = string.Empty;

    [ObservableProperty]
    private string _resolutionError = string.Empty;

    [ObservableProperty]
    private bool _isOrderBookLoading;

    [ObservableProperty]
    private bool _isHistoryLoading;

    [ObservableProperty]
    private bool _isResolutionLoading;

    /// <summary>概率历史回看天数（1 / 7 / 30）。</summary>
    [ObservableProperty]
    private int _historyDays = 7;

    public ObservableCollection<PredictionMarketRow> Markets { get; } = [];
    public ObservableCollection<PredictionOutcomeRow> Outcomes { get; } = [];

    /// <summary>候选市场默认只展示前几条，其余折叠，避免几十个选项占满整屏。</summary>
    private const int DefaultVisibleMarketCount = 8;

    [ObservableProperty]
    private bool _isMarketListExpanded;

    /// <summary>折叠时只给前 <see cref="DefaultVisibleMarketCount"/> 条，展开后给全部。</summary>
    public IReadOnlyList<PredictionMarketRow> VisibleMarkets => IsMarketListExpanded
        ? [.. Markets]
        : [.. Markets.Take(DefaultVisibleMarketCount)];

    public bool HasHiddenMarkets => Markets.Count > DefaultVisibleMarketCount;

    public string MarketListToggleText => IsMarketListExpanded
        ? "收起"
        : $"展开全部 {Markets.Count} 个";

    public bool HasDetailContent => Event is not null && Markets.Count > 0;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Event?.Description);
    public string DescriptionText => Event?.Description ?? string.Empty;

    /// <summary>事件元信息一行：市场数、流动性、24h 量与截止时间，避免再占一行标签。</summary>
    public string EventMeta
    {
        get
        {
            if (Event is null)
                return string.Empty;

            var deadline = Event.EndDate is { } endDate
                ? $"截止 {endDate.ToLocalTime():yyyy-MM-dd HH:mm}"
                : "截止时间未知";
            return $"{Markets.Count} 个独立市场 · 流动性 {PredictionEventRow.FormatMoney(Event.Liquidity)}"
                + $" · 24h 量 {PredictionEventRow.FormatMoney(Event.Volume24Hours)} · {deadline}";
        }
    }

    public string SelectedMarketTitle => SelectedMarket?.Title ?? string.Empty;
    public string SelectedMarketQuestion => SelectedMarket?.HasSeparateQuestion == true ? SelectedMarket.Question : string.Empty;
    public bool HasSelectedMarketQuestion => SelectedMarket?.HasSeparateQuestion == true;
    public string ResolutionSourceText => SelectedMarket?.Market.ResolutionSource
        ?? Event?.ResolutionSource
        ?? "来源未提供结算来源";

    public string ResolutionText
    {
        get
        {
            if (!string.IsNullOrEmpty(ResolutionError))
                return ResolutionError;
            if (IsResolutionLoading)
                return "正在加载结算状态…";
            if (Resolution is null)
                return "暂无结算记录；未结算不代表数据异常";
            var resolvedAt = Resolution.ResolvedAt.HasValue
                ? $" · {Resolution.ResolvedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
                : string.Empty;
            return $"{FormatResolutionStatus(Resolution.Status)}{resolvedAt}";
        }
    }

    public string PayoutText
    {
        get
        {
            if (Resolution is null || Resolution.Outcomes.Count == 0)
                return "结果明细未提供";
            var winners = Resolution.Outcomes
                .Where(outcome => outcome.IsWinner == true)
                .Select(outcome => OutcomeName(outcome.OutcomeIndex))
                .ToList();
            var payouts = Resolution.Outcomes
                .Where(outcome => outcome.PayoutPerShare.HasValue)
                .Select(outcome => $"{OutcomeName(outcome.OutcomeIndex)} {outcome.PayoutPerShare!.Value:0.##} USDC/份")
                .ToList();
            var parts = new List<string>();
            if (winners.Count > 0)
                parts.Add("获胜：" + string.Join(" / ", winners));
            if (payouts.Count > 0)
                parts.Add("每份赔付：" + string.Join(" · ", payouts));
            return parts.Count > 0 ? string.Join(" · ", parts) : "结果明细未提供";
        }
    }

    public string BookSummary
    {
        get
        {
            if (!string.IsNullOrEmpty(OrderBookError))
                return OrderBookError;
            if (IsOrderBookLoading)
                return "正在加载盘口…";
            if (OrderBook is null)
                return "当前 outcome 暂无盘口数据";
            return $"最优买价 {FormatProbability(OrderBook.BestBid)} · 最优卖价 {FormatProbability(OrderBook.BestAsk)} · 价差 {FormatProbability(OrderBook.Spread)}";
        }
    }

    public IReadOnlyList<PredictionPriceLevelRow> Bids => BuildLevels(OrderBook?.Bids);
    public IReadOnlyList<PredictionPriceLevelRow> Asks => BuildLevels(OrderBook?.Asks);
    public bool HasBids => Bids.Count > 0;
    public bool HasAsks => Asks.Count > 0;

    public IReadOnlyList<decimal> HistoryValues =>
        History?.Points.Select(point => point.Price).ToList() ?? [];
    public bool HasHistory => HistoryValues.Count > 1;

    public string HistoryMessage
    {
        get
        {
            if (!string.IsNullOrEmpty(HistoryError))
                return HistoryError;
            if (IsHistoryLoading)
                return "正在加载概率历史…";
            return HasHistory ? string.Empty : "该 outcome 暂无可展示的概率历史";
        }
    }

    public string HistoryChangeText => HasHistory
        ? $"首末变化 {FormatEdge(History!.Points[^1].Price - History.Points[0].Price)}"
        : string.Empty;
    public string HistoryStartText => HasHistory ? History!.Points[0].Timestamp.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture) : string.Empty;
    public string HistoryEndText => HasHistory ? History!.Points[^1].Timestamp.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture) : string.Empty;

    public bool IsOneDayHistory => HistoryDays == 1;
    public bool IsSevenDayHistory => HistoryDays == 7;
    public bool IsThirtyDayHistory => HistoryDays == 30;

    /// <summary>当前选中 outcome 的概率，作为详情区唯一的大号数值焦点。</summary>
    public string SelectedOutcomeProbabilityText => FormatProbability(SelectedOutcomePrice);

    private decimal? SelectedOutcomePrice => SelectedOutcome is { } outcome
        ? SelectedMarket?.Market.Outcomes.FirstOrDefault(item => item.Index == outcome.Index)?.Price
        : null;

    [RelayCommand]
    private Task SelectOutcomeAsync(PredictionOutcomeRow? outcome)
    {
        if (outcome is null)
            return Task.CompletedTask;

        if (!ReferenceEquals(SelectedOutcome, outcome))
            SelectedOutcome = outcome;
        return _outcomeLoadTask;
    }

    [RelayCommand]
    private Task SetHistoryDaysAsync(int days)
    {
        if (days is not (1 or 7 or 30) || days == HistoryDays)
            return Task.CompletedTask;

        HistoryDays = days;
        return ReloadHistoryAsync();
    }

    [RelayCommand]
    private void ToggleMarketList() => IsMarketListExpanded = !IsMarketListExpanded;

    partial void OnIsMarketListExpandedChanged(bool value) => NotifyMarketListChanged();

    private void NotifyMarketListChanged()
    {
        OnPropertyChanged(nameof(VisibleMarkets));
        OnPropertyChanged(nameof(HasHiddenMarkets));
        OnPropertyChanged(nameof(MarketListToggleText));
    }

    private void ResetDetailState()
    {
        _marketLoadVersion++;
        _outcomeLoadVersion++;
        _marketLoadTask = Task.CompletedTask;
        _outcomeLoadTask = Task.CompletedTask;
        ResetAnalysisState();
        ResetScanState();
        Event = null;
        SelectedOutcome = null;
        SelectedMarket = null;
        Markets.Clear();
        Outcomes.Clear();
        IsMarketListExpanded = false;
        OrderBook = null;
        History = null;
        Resolution = null;
        OrderBookError = string.Empty;
        HistoryError = string.Empty;
        ResolutionError = string.Empty;
        IsOrderBookLoading = false;
        IsHistoryLoading = false;
        IsResolutionLoading = false;
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(DescriptionText));
        OnPropertyChanged(nameof(HasDetailContent));
        NotifyMarketListChanged();
        NotifyOutcomeStateChanged();
        NotifyResolutionChanged();
    }

    private void NotifyOutcomeStateChanged()
    {
        OnPropertyChanged(nameof(BookSummary));
        OnPropertyChanged(nameof(Bids));
        OnPropertyChanged(nameof(Asks));
        OnPropertyChanged(nameof(HasBids));
        OnPropertyChanged(nameof(HasAsks));
        OnPropertyChanged(nameof(HistoryValues));
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HistoryMessage));
        OnPropertyChanged(nameof(HistoryChangeText));
        OnPropertyChanged(nameof(HistoryStartText));
        OnPropertyChanged(nameof(HistoryEndText));
        OnPropertyChanged(nameof(SelectedOutcomeProbabilityText));
        OnPropertyChanged(nameof(SelectedMarketTitle));
        OnPropertyChanged(nameof(SelectedMarketQuestion));
        OnPropertyChanged(nameof(HasSelectedMarketQuestion));
        OnPropertyChanged(nameof(ResolutionSourceText));
        NotifyRiskChanged();
    }

    private void NotifyResolutionChanged()
    {
        OnPropertyChanged(nameof(ResolutionText));
        OnPropertyChanged(nameof(PayoutText));
        NotifyRiskChanged();
    }

    private IReadOnlyList<PredictionPriceLevelRow> BuildLevels(IReadOnlyList<PredictionPriceLevel>? levels)
    {
        if (levels is not { Count: > 0 })
            return [];

        var maxSize = new[] { OrderBook?.Bids, OrderBook?.Asks }
            .Where(side => side is { Count: > 0 })
            .SelectMany(side => side!)
            .Select(level => level.Size)
            .DefaultIfEmpty(0)
            .Max();

        return [.. levels.Take(5).Select(level => new PredictionPriceLevelRow(level, maxSize))];
    }

    private string OutcomeName(int index) =>
        SelectedMarket?.Market.Outcomes.FirstOrDefault(outcome => outcome.Index == index)?.Name
        ?? $"Outcome {index + 1}";

    private static string FormatResolutionStatus(string status) => status switch
    {
        "resolved" or "RESOLVED" => "已结算",
        "posed" or "proposed" or "PRICE_PROPOSED" => "待结算提案",
        "disputed" or "challenged" or "PRICE_DISPUTED" => "争议中",
        "REGISTERED" or "UNPAUSED" => "交易中",
        "PAUSED" => "已暂停",
        "REMOVED" => "已移除",
        _ => status
    };

    public static string FormatProbability(decimal? value) =>
        value.HasValue ? (value.Value * 100).ToString("0.##", CultureInfo.CurrentCulture) + "%" : "—";

    public static string FormatEdge(decimal? value) =>
        value.HasValue
            ? (value.Value * 100).ToString("+0.##;-0.##;0", CultureInfo.CurrentCulture) + " 个百分点"
            : "—";
}
