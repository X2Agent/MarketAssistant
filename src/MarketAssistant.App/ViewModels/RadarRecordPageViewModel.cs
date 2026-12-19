using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Arbitrage;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 套利雷达「战绩」分段：满足告警条件的资金费类机会（跨所费率差、期现基差）记入后，
/// 满 7 天用对应场所已结算的资金费核对当时按费率外推的收益。
/// 已评估与待评估分两组展示：7 天内新记录常多于一张卡的容量，混排会把已有结论的记录挤出列表。
/// 只读：判定与文案全部取自 <see cref="RadarRecord"/> / <see cref="RadarRecordSummary"/>，页面不重算。
/// 首次加载、整页失败与「还没有记录」由状态浮层表达，失败态带重试入口。
/// </summary>
public partial class RadarRecordPageViewModel : ViewModelBase
{
    private readonly RadarRecordService _radarRecordService;

    /// <summary>已评估（含无数据）的记录，窗口结束时间新到旧。</summary>
    public ObservableCollection<RadarRecordRow> EvaluatedRows { get; } = [];

    /// <summary>待评估的记录，最先到期的在前。</summary>
    public ObservableCollection<RadarRecordRow> PendingRows { get; } = [];

    [ObservableProperty]
    private RadarRecordSummary? _summary;

    [ObservableProperty]
    private string _evaluatedHeader = "已评估";

    [ObservableProperty]
    private string _pendingHeader = "待评估";

    [ObservableProperty]
    private bool _hasEvaluatedRows;

    [ObservableProperty]
    private bool _hasPendingRows;

    /// <summary>汇总卡里的「最早到期」一行；没有待评估记录时为空串。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEarliestDue))]
    private string _earliestDueText = string.Empty;

    public bool HasEarliestDue => EarliestDueText.Length > 0;

    /// <summary>刷新反馈：上次刷新时刻与本次新评估的条数，让“没有新结果”与“没点上”可以区分。</summary>
    [ObservableProperty]
    private string _lastRefreshText = string.Empty;

    /// <summary>有记录窗口已走完、却因取已结算资金费失败而仍待评估时的提示；空串表示没有。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEvaluationFailures))]
    private string _evaluationFailureText = string.Empty;

    public bool HasEvaluationFailures => EvaluationFailureText.Length > 0;

    public string RefreshText => IsLoading ? "刷新中…" : "刷新";

    public RadarRecordPageViewModel(
        RadarRecordService radarRecordService,
        ILogger<RadarRecordPageViewModel> logger)
        : base(logger)
    {
        _radarRecordService = radarRecordService;
        EmptyMessage = "还没有雷达机会记录：开启套利雷达后，满足告警条件的资金费类机会会自动记在这里（不依赖告警开关）；满 7 天后打开或刷新本页会用已结算的资金费核对当时的预期。";
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(IsLoading))
                OnPropertyChanged(nameof(RefreshText));
        };

        SetRetryCommand(RefreshAsync);
        _ = RefreshAsync();
    }

    /// <summary>
    /// 读取战绩：评估窗口已走完的记录（要取场所的已结算资金费）并取汇总与两组记录。
    /// 读写库失败向外抛出，由状态浮层显示失败与重试；单条取数失败不算整块失败，只提示它们仍待评估。
    /// </summary>
    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(async cancellationToken =>
    {
        var now = DateTimeOffset.UtcNow;
        var overview = await _radarRecordService.GetOverviewAsync(now, cancellationToken);
        var summary = overview.Summary;
        Replace(EvaluatedRows, overview.Evaluated.Select(record => new RadarRecordRow(record, now)));
        Replace(PendingRows, overview.Pending.Select(record => new RadarRecordRow(record, now)));
        HasEvaluatedRows = EvaluatedRows.Count > 0;
        HasPendingRows = PendingRows.Count > 0;

        var evaluated = summary.Settled + summary.NoData;
        EvaluatedHeader = evaluated > EvaluatedRows.Count
            ? $"已评估（{evaluated} 条，最近的在前，列出 {EvaluatedRows.Count} 条）"
            : $"已评估（{evaluated} 条，最近的在前）";
        PendingHeader = summary.Pending > PendingRows.Count
            ? $"待评估（{summary.Pending} 条，最先到期的在前，列出 {PendingRows.Count} 条）"
            : $"待评估（{summary.Pending} 条，最先到期的在前）";
        EarliestDueText = overview.Pending.Count == 0 ? string.Empty : DescribeEarliestDue(overview.Pending[0].WindowEnd, now);

        LastRefreshText = $"上次刷新 {now.ToLocalTime():HH:mm:ss} · 本次新评估 {overview.NewlyEvaluated} 条";
        EvaluationFailureText = overview.EvaluationFailures == 0
            ? string.Empty
            : $"{overview.EvaluationFailures} 条机会的评估窗口已走完，但取已结算资金费失败，仍待评估。稍后点击“刷新”重试。";
        // 没有记录时不赋值：空态由状态浮层承担，页面不该显示一份"0/30"的空汇总
        var hasRecords = summary.Total > 0;
        Summary = hasRecords ? summary : null;
        return hasRecords;
    }, "加载雷达战绩");

    private static string DescribeEarliestDue(DateTimeOffset windowEnd, DateTimeOffset now)
    {
        var earliest = $"最早到期 {windowEnd.ToLocalTime():MM-dd HH:mm}";
        var remaining = windowEnd - now;
        if (remaining <= TimeSpan.Zero)
            return $"{earliest}（已到期，取已结算资金费失败，刷新时重试）";

        return remaining.TotalHours < 1
            ? $"{earliest}（还有不到 1 小时）"
            : $"{earliest}（还有 {remaining.Days} 天 {remaining.Hours} 小时）";
    }
}
