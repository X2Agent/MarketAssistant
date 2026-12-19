using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 策略运行页的「对冲组」分段与孤腿横幅。对冲组跨越两个交易环境，所以它不属于任何环境分组，在交易台里只有一个实例。
/// 组的变化由 <see cref="HedgeGroupService.GroupsChanged"/> 触发整页重读，实时读数由 <see cref="HedgeMonitor.SnapshotsChanged"/> 原地更新，
/// 两者都来自后台线程，统一切回 UI 线程；平仓与孤腿处理都要用户在确认框里批准，不批准就什么都不发生。
/// </summary>
public sealed partial class HedgeGroupsViewModel : ViewModelBase, IDisposable
{
    private const int HistoryLimit = 30;

    /// <summary>平仓没有全部完成时的提示要说明哪条腿没平掉，停留得比默认的 3 秒久。</summary>
    private const int WarningDurationMs = 8000;

    private readonly HedgeGroupService _service;
    private readonly HedgeMonitor _monitor;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;
    private int _refreshVersion;

    public override string Title => "对冲组";

    /// <summary>持有中、进行中与孤腿的组，新开的在前。</summary>
    public ObservableCollection<HedgeGroupRowViewModel> LiveGroups { get; } = [];

    /// <summary>已结束（已平仓、开仓失败）的组，最近的在前，只列最近一批。</summary>
    public ObservableCollection<HedgeGroupRowViewModel> HistoryGroups { get; } = [];

    public bool HasLiveGroups => LiveGroups.Count > 0;

    public bool HasHistory => HistoryGroups.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOrphans), nameof(OrphanBannerText))]
    private int _orphanCount;

    /// <summary>有孤腿：只剩一条腿的对冲没有对冲效果，是单边价格风险，交易台在页签栏之下给出横幅（任何页签都看得见）。</summary>
    public bool HasOrphans => OrphanCount > 0;

    public string OrphanBannerText =>
        $"有 {OrphanCount} 个对冲组只剩一条腿（孤腿）：现在是没有对冲的单边价格风险，请核对交易所持仓，并在「对冲组」里处理。";

    public HedgeGroupsViewModel(
        HedgeGroupService service,
        HedgeMonitor monitor,
        IDialogService dialogService,
        INotificationService notificationService,
        ILogger<HedgeGroupsViewModel> logger)
        : base(logger)
    {
        _service = service;
        _monitor = monitor;
        _dialogService = dialogService;
        _notificationService = notificationService;

        _service.GroupsChanged += OnGroupsChanged;
        _monitor.SnapshotsChanged += OnSnapshotsChanged;

        SetRetryCommand(RefreshAsync);
        RefreshCommand.Execute(null);
    }

    protected override void OnBusyChanged()
    {
        CloseGroupCommand.NotifyCanExecuteChanged();
        ResolveOrphanCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 重读全部对冲组并重建两个分区。允许并发进入：组在开仓过程中会连续变化、每次变化都触发一次重读，
    /// 丢掉其中任何一次都会让页面停在过时的状态；所以每次读取都进入，但只有最新开始的那次写入页面，
    /// 先开始却后读完的旧结果不能盖掉新结果。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshAsync()
    {
        var version = ++_refreshVersion;
        await LoadAsync(async ct =>
        {
            var groups = await _service.GetGroupsAsync(ct);
            if (version != _refreshVersion)
                return true;

            // 「没有对冲组」是正常状态而不是空数据页：两个分区各自用提示说明，所以总是 Ready
            Replace(LiveGroups, groups
                .Where(group => group.State is not (HedgeState.Closed or HedgeState.Failed))
                .OrderByDescending(group => group.OpenedAt)
                .Select(CreateRow));
            Replace(HistoryGroups, groups
                .Where(group => group.State is HedgeState.Closed or HedgeState.Failed)
                .OrderByDescending(group => group.ClosedAt ?? group.OpenedAt)
                .Take(HistoryLimit)
                .Select(CreateRow));
            OrphanCount = groups.Count(group => group.State == HedgeState.Orphaned);
            OnPropertyChanged(nameof(HasLiveGroups));
            OnPropertyChanged(nameof(HasHistory));
            return true;
        }, "加载对冲组");
    }

    private HedgeGroupRowViewModel CreateRow(HedgeGroup group) =>
        new(group, _monitor.Snapshots.GetValueOrDefault(group.Id), CloseGroupCommand, ResolveOrphanCommand);

    /// <summary>平仓一个对冲组（含孤腿）：用户批准的是对这一个组、确认框里列出的这几条腿的平仓，不是笼统的授权。</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task CloseGroupAsync(HedgeGroupRowViewModel row)
    {
        // 危险动作：确认钮用危险色，默认焦点与 Esc 落在「取消」；资金相关的确认置顶，不被全屏应用遮住
        var confirmed = await _dialogService.ShowConfirmationAsync(
            row.IsOrphaned ? "平掉孤腿" : "平仓对冲组",
            row.CloseConfirmationText,
            "确认平仓",
            "取消",
            topmost: true,
            destructive: true);
        if (!confirmed)
            return;

        await SafeExecuteAsync(async () =>
        {
            var result = await _service.CloseAsync(row.GroupId, "用户手动平仓");
            if (result.Success)
                _notificationService.ShowSuccess(result.Message);
            else
                _notificationService.ShowWarning(result.Message, WarningDurationMs);
        }, "对冲组平仓");
    }

    /// <summary>
    /// 孤腿的收尾确认：用户在交易所核对并处理完持仓后才点。服务会再向交易所核对一次——仍有持仓就拒绝，所以这里不是「忽略风险」的捷径。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task ResolveOrphanAsync(HedgeGroupRowViewModel row)
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
            "标记孤腿已处理",
            $"{row.Title}\n\n只在你已经在交易所处理完这个组的持仓（平掉剩余的腿，或核对过订单确实没有成交）之后使用。\n\n" +
            "系统会向交易所再核对一次：这个组仍有持仓会被拒绝；状态未知的腿会记为没有成交，净盈亏不含它。是否继续？",
            "我已处理",
            "取消",
            topmost: true);
        if (!confirmed)
            return;

        await SafeExecuteAsync(async () =>
        {
            var result = await _service.ResolveOrphanAsync(row.GroupId);
            _notificationService.ShowInfo(result.Message);
        }, "处理孤腿");
    }

    private bool CanOperate() => !IsBusy;

    private void OnGroupsChanged() => Dispatcher.UIThread.Post(() => RefreshCommand.Execute(null));

    private void OnSnapshotsChanged() => Dispatcher.UIThread.Post(ApplySnapshots);

    /// <summary>把监控最近一次的读数分发给持有中的行。</summary>
    public void ApplySnapshots()
    {
        foreach (var row in LiveGroups)
            row.ApplySnapshot(_monitor.Snapshots.GetValueOrDefault(row.GroupId));
    }

    public void Dispose()
    {
        _service.GroupsChanged -= OnGroupsChanged;
        _monitor.SnapshotsChanged -= OnSnapshotsChanged;
    }
}
