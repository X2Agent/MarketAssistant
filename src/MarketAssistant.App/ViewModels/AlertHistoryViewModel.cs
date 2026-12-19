using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Market;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 告警历史 ViewModel：从统一告警中心加载当前市场的最近告警事件，支持按级别/标的关键词筛选、
/// 手动刷新、全部标记已读，以及对套利雷达机会告警一键查看雷达。
/// 随告警页创建，页面销毁时解除订阅。
/// </summary>
public partial class AlertHistoryViewModel : ViewModelBase, IDisposable
{
    private readonly IAlertCenterService _alertCenterService;
    private readonly MarketContext _marketContext;
    private readonly List<AlertEvent> _allAlerts = [];
    private bool _disposed;

    public ObservableCollection<AlertEvent> Alerts { get; } = [];

    /// <summary>级别筛选项（Level 为 null 表示全部级别）。</summary>
    public ObservableCollection<AlertLevelFilterOption> LevelFilters { get; } =
    [
        new("全部级别", null),
        new("提示", AlertLevel.Info),
        new("警告", AlertLevel.Warning),
        new("紧急", AlertLevel.Critical)
    ];

    [ObservableProperty]
    private AlertLevelFilterOption? _selectedLevelFilter;

    /// <summary>标的关键词（匹配标的代码或告警标题，忽略大小写）。</summary>
    [ObservableProperty]
    private string _symbolFilterText = string.Empty;

    /// <summary>当前筛选结果数量展示文本，如"共 12 条"。</summary>
    [ObservableProperty]
    private string _visibleCountText = string.Empty;

    public AlertHistoryViewModel(
        IAlertCenterService alertCenterService,
        MarketContext marketContext,
        ILogger? logger = null)
        : base(logger)
    {
        _alertCenterService = alertCenterService;
        _marketContext = marketContext;
        SelectedLevelFilter = LevelFilters[0];
        EmptyMessage = "暂无告警记录";
        SetRetryCommand(() => LoadAlertsAsync());
        _alertCenterService.AlertsChanged += OnAlertsChanged;
        SubscribeToMarketChanges(marketContext);
        _ = LoadAlertsAsync();
    }

    protected override void OnMarketChanged(MarketType newMarket)
    {
        if (_disposed)
            return;

        // 历史只展示当前市场：丢弃上一市场的在途结果与残留列表，回到首屏骨架而不是假空态
        InvalidateActiveLoad();
        ResetLoadState();
        _allAlerts.Clear();
        Alerts.Clear();
        _ = LoadAlertsAsync();
    }

    /// <summary>告警集合变化回调（新告警/合并/已读），切回 UI 线程刷新。</summary>
    private void OnAlertsChanged()
    {
        if (_disposed)
            return;

        Dispatcher.UIThread.Post(() => _ = LoadAlertsAsync());
    }

    /// <summary>手动刷新。</summary>
    [RelayCommand]
    private async Task RefreshAsync() => await LoadAlertsAsync();

    /// <summary>全部标记已读（当前市场；同时清除导航未读徽标）。</summary>
    [RelayCommand]
    private async Task MarkAllReadAsync()
        => await SafeExecuteAsync(
            () => _alertCenterService.MarkAllReadAsync(_marketContext.CurrentMarket),
            "标记告警已读");

    /// <summary>
    /// 套利雷达机会告警一键跳转交易台的套利雷达页签核对；只是导航，雷达没有任何下单入口。
    /// 历史只含当前市场的告警，点击时市场必然一致。
    /// </summary>
    [RelayCommand]
    private void ShowRadar(AlertEvent alert)
        => WeakReferenceMessenger.Default.Send(new NavigationMessage("Trading", TradingDeskTab.Radar));

    partial void OnSelectedLevelFilterChanged(AlertLevelFilterOption? value) => ApplyFilter();

    partial void OnSymbolFilterTextChanged(string value) => ApplyFilter();

    /// <summary>加载当前市场的最近告警（新→旧），保留全量副本供级别/关键词筛选。</summary>
    private async Task LoadAlertsAsync()
    {
        if (_disposed)
            return;

        var market = _marketContext.CurrentMarket;
        await LoadAsync(async _ =>
        {
            var alerts = await _alertCenterService.GetRecentAlertsAsync(market, 200);
            if (_disposed || market != _marketContext.CurrentMarket)
                return false;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || market != _marketContext.CurrentMarket)
                    return;

                _allAlerts.Clear();
                _allAlerts.AddRange(alerts);
                ApplyFilter();
            });

            return _allAlerts.Count > 0;
        }, "加载告警历史");
    }

    /// <summary>
    /// 按当前筛选条件重建可见集合并同步空态文案：
    /// 全量为空是"无告警记录"，筛选后为空是"无匹配告警"，两者提示不同。
    /// </summary>
    private void ApplyFilter()
    {
        var filtered = _allAlerts.Where(MatchesFilter).ToList();

        Alerts.Clear();
        foreach (var alert in filtered)
            Alerts.Add(alert);

        VisibleCountText = $"共 {filtered.Count} 条";

        if (_allAlerts.Count == 0)
        {
            EmptyMessage = "暂无告警记录";
        }
        else if (filtered.Count == 0)
        {
            SetEmpty("没有符合当前筛选条件的告警");
        }
        else if (State == LoadState.Empty)
        {
            SetReady();
        }
    }

    private bool MatchesFilter(AlertEvent alert)
        => AlertHistoryFilter.Matches(
            alert,
            SelectedLevelFilter?.Level,
            SymbolFilterText);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _alertCenterService.AlertsChanged -= OnAlertsChanged;
        UnsubscribeFromMarketChanges(_marketContext);
        GC.SuppressFinalize(this);
    }
}

/// <summary>告警级别筛选项（Level 为 null 表示全部级别）。</summary>
public sealed record AlertLevelFilterOption(string Text, AlertLevel? Level);
