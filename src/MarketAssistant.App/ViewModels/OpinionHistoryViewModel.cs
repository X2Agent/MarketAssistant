using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Services.Archive;
using Microsoft.Extensions.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MarketAssistant.ViewModels;

public sealed partial class OpinionHistoryViewModel : ViewModelBase
{
    private readonly ReportArchiveService _archive;
    private int _generation;

    public OpinionHistoryViewModel(ReportArchiveService archive, ILogger logger) : base(logger)
    {
        _archive = archive;
        EmptyMessage = "没有符合筛选条件的报告。";
        SetRetryCommand(() => RefreshAsync());
    }

    public IReadOnlyList<OpinionMarketFilter> Markets { get; } =
        [new("全部市场", null), new("虚拟币", MarketType.Crypto), new("A 股", MarketType.AShare)];

    [ObservableProperty] private OpinionMarketFilter? _selectedMarket;
    [ObservableProperty] private string? _assetFilter;
    [ObservableProperty] private bool _trackedOnly = true;
    [ObservableProperty] private string _fromDateText = string.Empty;
    [ObservableProperty] private string _throughDateText = string.Empty;
    [ObservableProperty] private IReadOnlyList<TrackedOpinionRow> _opinions = [];

    public void Reset(MarketType? market)
    {
        _generation++;
        InvalidateActiveLoad();
        ResetLoadState();
        SelectedMarket = Markets.First(option => option.Market == (market is MarketType.Crypto or MarketType.AShare ? market : null));
        AssetFilter = null;
        TrackedOnly = true;
        FromDateText = string.Empty;
        ThroughDateText = string.Empty;
        Opinions = [];
    }

    [RelayCommand]
    public Task RefreshAsync()
    {
        var generation = ++_generation;
        return LoadAsync(async cancellationToken =>
        {
            var fromDate = ParseDate(FromDateText, "起始日期");
            var throughDate = ParseDate(ThroughDateText, "结束日期");
            if (fromDate > throughDate)
                throw new FriendlyException("起始日期不能晚于结束日期。");

            var opinions = await _archive.GetOpinionTimelineAsync(SelectedMarket?.Market, AssetFilter, fromDate, throughDate, TrackedOnly,
                cancellationToken: cancellationToken);
            if (generation == _generation)
                Opinions = opinions.Select(opinion => new TrackedOpinionRow(opinion)).ToList();
            return opinions.Count > 0;
        }, "加载追踪时间线");
    }
    private static DateTime? ParseDate(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
            return date;
        throw new FriendlyException($"{name}格式应为 YYYY-MM-DD。");
    }
}

public sealed record OpinionMarketFilter(string Name, MarketType? Market)
{
    public override string ToString() => Name;
}

public sealed record TrackedOpinionRow(TrackedOpinion Opinion)
{
    public ReportSummary Report => Opinion.Report;
    public string Title => $"{Report.AssetCode} · {Report.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
    public string MarketText => Report.MarketType switch
    {
        MarketType.Crypto => "虚拟币",
        MarketType.AShare => "A 股",
        _ => "市场未记录"
    };
    public string StateText => Opinion.IsPaused switch { true => "已暂停", false => "追踪中", null => "未追踪" };
}
