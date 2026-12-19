using System.Reflection;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

/// <summary>
/// 对冲组页：持有中与已结束分区、孤腿计数与横幅文案、监控读数的原地更新，以及平仓与孤腿处理必须先经用户确认——
/// 用户不批准就不下任何单。服务与监控是真实的（真实仓储与风控、假交易所），只有对话框与通知是替身。
/// </summary>
[TestClass]
public sealed class HedgeGroupsViewModelTest
{
    private readonly Mock<IDialogService> _dialog = new();
    private readonly Mock<INotificationService> _notifications = new();
    private HedgeRig? _rig;
    private HedgeMonitor? _monitor;
    private HedgeGroupsViewModel? _viewModel;

    [TestCleanup]
    public void Cleanup()
    {
        _viewModel?.Dispose();
        _monitor?.Dispose();
        _rig?.Dispose();
    }

    private async Task<HedgeGroupsViewModel> CreateViewModelAsync(HedgeRig rig, bool confirm = true)
    {
        _rig = rig;
        _monitor = new HedgeMonitor(rig.Service, rig.Runtimes, rig.Derivatives, NullLogger<HedgeMonitor>.Instance, adviceInterval: TimeSpan.Zero);
        _dialog.Setup(dialog => dialog.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(confirm);

        var viewModel = new HedgeGroupsViewModel(
            rig.Service, _monitor, _dialog.Object, _notifications.Object, NullLogger<HedgeGroupsViewModel>.Instance);
        // 构造时发起的首次加载：等它读完再断言，也避免测试结束释放仓储时它还在读
        await viewModel.RefreshCommand.ExecutionTask!;
        return _viewModel = viewModel;
    }

    private static async Task<(HedgeRig Rig, HedgeGroup Group)> OpenGroupAsync()
    {
        var rig = new HedgeRig();
        rig.Okx.FillPrice = 50_100m;
        var opened = await rig.Service.OpenAsync(rig.FundingSpreadPlan());
        Assert.IsTrue(opened.Success, opened.Message);
        return (rig, opened.Group!);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_ShouldSplitGroupsIntoLiveAndHistoryAndCountTheOrphans()
    {
        var rig = new HedgeRig();
        await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "BTC");
        await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Failed, baseAsset: "ETH");
        await rig.InsertGroupAsync(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, baseAsset: "SOL");
        await rig.InsertGroupAsync(HedgeState.Failed, HedgeLegStatus.Failed, HedgeLegStatus.Failed, baseAsset: "XRP");

        var viewModel = await CreateViewModelAsync(rig);

        CollectionAssert.AreEquivalent(new[] { "BTC", "ETH" }, viewModel.LiveGroups.Select(row => row.Group.BaseAsset).ToArray(), "孤腿还有敞口，留在持有中的分区");
        CollectionAssert.AreEquivalent(new[] { "SOL", "XRP" }, viewModel.HistoryGroups.Select(row => row.Group.BaseAsset).ToArray());
        Assert.IsTrue(viewModel.HasLiveGroups);
        Assert.IsTrue(viewModel.HasHistory);
        Assert.AreEqual(1, viewModel.OrphanCount);
        Assert.IsTrue(viewModel.HasOrphans);
        StringAssert.Contains(viewModel.OrphanBannerText, "有 1 个对冲组只剩一条腿");
        Assert.IsTrue(viewModel.IsReady);
        Assert.IsTrue(viewModel.HasLoadedContent);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithoutAnyGroup_ShouldBeReadyWithEmptyPartitionsAndNoBanner()
    {
        var viewModel = await CreateViewModelAsync(new HedgeRig());

        Assert.IsTrue(viewModel.IsReady, "没有对冲组是正常状态，不是空数据页或失败");
        Assert.IsFalse(viewModel.HasLiveGroups);
        Assert.IsFalse(viewModel.HasHistory);
        Assert.IsFalse(viewModel.HasOrphans);
        Assert.AreEqual(0, viewModel.OrphanCount);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_ShouldListNewestLiveGroupsFirstAndTheMostRecentlyClosedHistoryFirst()
    {
        var rig = new HedgeRig();
        var older = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "BTC");
        var newer = await rig.InsertGroupAsync(HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open, baseAsset: "ETH");
        await rig.BackdateGroupAsync(older.Id, TimeSpan.FromDays(3));
        var closedEarly = await rig.InsertGroupAsync(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, baseAsset: "SOL");
        var closedLate = await rig.InsertGroupAsync(HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed, baseAsset: "XRP");
        closedEarly.ClosedAt = DateTimeOffset.UtcNow.AddDays(-2);
        closedLate.ClosedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await rig.Service.Repository.UpdateGroupAsync(closedEarly);
        await rig.Service.Repository.UpdateGroupAsync(closedLate);

        var viewModel = await CreateViewModelAsync(rig);

        CollectionAssert.AreEqual(new[] { newer.Id, older.Id }, viewModel.LiveGroups.Select(row => row.GroupId).ToArray());
        CollectionAssert.AreEqual(new[] { closedLate.Id, closedEarly.Id }, viewModel.HistoryGroups.Select(row => row.GroupId).ToArray());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ApplySnapshots_ShouldHandTheMonitorReadingsToTheSameLiveRowsWithoutRebuildingThem()
    {
        var (rig, group) = await OpenGroupAsync();
        rig.Okx.MarkPrice = 50_500m;
        rig.Okx.LiquidationPrices["BTCUSDT"] = 55_550m;
        rig.Binance.MarkPrice = 50_500m;
        rig.Binance.LiquidationPrices["BTCUSDT"] = 45_450m;
        var viewModel = await CreateViewModelAsync(rig);
        var row = viewModel.LiveGroups.Single();
        Assert.IsFalse(row.HasSnapshot, "监控还没读过");

        await _monitor!.RunOnceAsync(default);
        viewModel.ApplySnapshots();

        Assert.AreSame(row, viewModel.LiveGroups.Single(), "读数原地更新，行不重建（否则展开状态与按钮焦点每分钟丢一次）");
        Assert.AreEqual(group.Id, row.GroupId);
        Assert.IsTrue(row.HasSnapshot);
        Assert.AreEqual("+4.00 USDT", row.UnrealizedPnlText);
        Assert.AreEqual("10.0%", row.LiquidationDistanceText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_AfterTheMonitorHasRead_ShouldGiveNewRowsTheirLatestReadingRightAway()
    {
        var (rig, _) = await OpenGroupAsync();
        rig.Okx.MarkPrice = 50_500m;
        rig.Binance.MarkPrice = 50_500m;
        var viewModel = await CreateViewModelAsync(rig);
        await _monitor!.RunOnceAsync(default);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.IsTrue(viewModel.LiveGroups.Single().HasSnapshot, "组一变化整页重建时，新行不能先显示成「没有读数」再等下一分钟");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseGroup_WhenTheUserDeclines_ShouldPlaceNoOrderAndKeepTheGroupOpen()
    {
        var (rig, _) = await OpenGroupAsync();
        var viewModel = await CreateViewModelAsync(rig, confirm: false);

        await viewModel.CloseGroupCommand.ExecuteAsync(viewModel.LiveGroups.Single());

        Assert.IsEmpty(rig.Okx.Closes);
        Assert.IsEmpty(rig.Binance.Closes);
        Assert.AreEqual(HedgeState.Open, (await rig.Service.GetGroupsAsync()).Single().State);
        _notifications.Verify(notifications => notifications.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseGroup_ShouldAskWithAPinnedDestructiveDialogThatNamesEveryLeg()
    {
        var (rig, _) = await OpenGroupAsync();
        var viewModel = await CreateViewModelAsync(rig, confirm: false);

        await viewModel.CloseGroupCommand.ExecuteAsync(viewModel.LiveGroups.Single());

        // 资金相关的确认置顶（不被全屏应用遮住后静默超时），确认钮用危险色，默认焦点与 Esc 落在「取消」
        _dialog.Verify(dialog => dialog.ShowConfirmationAsync(
            "平仓对冲组",
            It.Is<string>(message => message.Contains("买入平空", StringComparison.Ordinal) && message.Contains("卖出平多", StringComparison.Ordinal)),
            "确认平仓", "取消", It.IsAny<CancellationToken>(), true, true), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseGroup_WhenTheUserConfirms_ShouldCloseBothLegsAndMoveTheGroupToHistory()
    {
        var (rig, _) = await OpenGroupAsync();
        var viewModel = await CreateViewModelAsync(rig);

        await viewModel.CloseGroupCommand.ExecuteAsync(viewModel.LiveGroups.Single());
        await viewModel.RefreshCommand.ExecuteAsync(null); // 组变化事件投递到 UI 线程；测试进程没有 UI 线程消息循环，直接触发它会做的重读

        Assert.HasCount(1, rig.Okx.Closes);
        Assert.HasCount(1, rig.Binance.Closes);
        Assert.IsEmpty(viewModel.LiveGroups);
        var closed = viewModel.HistoryGroups.Single();
        Assert.IsTrue(closed.IsClosed);
        Assert.AreEqual("用户手动平仓", closed.ExitReason);
        _notifications.Verify(notifications => notifications.ShowSuccess(
            It.Is<string>(message => message.StartsWith("已平仓", StringComparison.Ordinal)), It.IsAny<int>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CloseGroup_WhenOneLegCannotBeClosed_ShouldWarnWithTheLegThatRemainsAndShowTheOrphanBanner()
    {
        var (rig, _) = await OpenGroupAsync();
        rig.Binance.OnPlace = order => order.ReduceOnly ? throw new FriendlyException("平仓被拒") : null;
        var viewModel = await CreateViewModelAsync(rig);

        await viewModel.CloseGroupCommand.ExecuteAsync(viewModel.LiveGroups.Single());
        await viewModel.RefreshCommand.ExecuteAsync(null);

        _notifications.Verify(notifications => notifications.ShowWarning(
            It.Is<string>(message => message.Contains("没有平掉", StringComparison.Ordinal)), It.IsInRange(5000, int.MaxValue, Moq.Range.Inclusive)), Times.Once);
        _notifications.Verify(notifications => notifications.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.AreEqual(1, viewModel.OrphanCount, "只平掉一条腿：剩下的就是孤腿，要有横幅");
        Assert.IsTrue(viewModel.LiveGroups.Single().IsOrphaned);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphan_WhenTheUserDeclines_ShouldTouchNothing()
    {
        var rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Pending, HedgeLegStatus.Pending);
        var viewModel = await CreateViewModelAsync(rig, confirm: false);

        await viewModel.ResolveOrphanCommand.ExecuteAsync(viewModel.LiveGroups.Single());

        Assert.AreEqual(HedgeState.Orphaned, (await rig.Service.GetGroupsAsync()).Single(candidate => candidate.Id == group.Id).State);
        _notifications.Verify(notifications => notifications.ShowInfo(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphan_WhileALegIsStillHeld_ShouldSurfaceTheRefusalAndKeepTheOrphan()
    {
        var rig = new HedgeRig();
        var group = await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Open, HedgeLegStatus.Pending);
        rig.Okx.Positions["BTCUSDT"] = -0.04m;
        var viewModel = await CreateViewModelAsync(rig);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => viewModel.ResolveOrphanCommand.ExecuteAsync(viewModel.LiveGroups.Single()));

        StringAssert.Contains(exception.Message, "仍有持仓");
        Assert.AreEqual(HedgeState.Orphaned, (await rig.Service.GetGroupsAsync()).Single(candidate => candidate.Id == group.Id).State);
        _notifications.Verify(notifications => notifications.ShowInfo(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResolveOrphan_AfterTheUserHandledTheExchange_ShouldReleaseTheBannerAndMoveTheGroupToHistory()
    {
        var rig = new HedgeRig();
        await rig.InsertGroupAsync(HedgeState.Orphaned, HedgeLegStatus.Pending, HedgeLegStatus.Pending);
        var viewModel = await CreateViewModelAsync(rig);
        Assert.IsTrue(viewModel.HasOrphans);

        await viewModel.ResolveOrphanCommand.ExecuteAsync(viewModel.LiveGroups.Single());
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.HasOrphans, "孤腿处理完，横幅消失");
        Assert.IsEmpty(viewModel.LiveGroups);
        Assert.HasCount(1, viewModel.HistoryGroups);
        _notifications.Verify(notifications => notifications.ShowInfo(It.IsAny<string>(), It.IsAny<int>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Dispose_ShouldUnsubscribeFromTheServiceAndTheMonitor()
    {
        var viewModel = await CreateViewModelAsync(new HedgeRig());
        Assert.AreEqual(1, SubscriberCount(_rig!.Service, "GroupsChanged"));
        Assert.AreEqual(1, SubscriberCount(_monitor!, "SnapshotsChanged"));

        viewModel.Dispose();

        Assert.AreEqual(0, SubscriberCount(_rig.Service, "GroupsChanged"), "单例服务不会随页面释放，不退订就会一直持有并刷新已关闭的页面");
        Assert.AreEqual(0, SubscriberCount(_monitor!, "SnapshotsChanged"));
    }

    /// <summary>事件由后台线程触发后投递到 UI 线程，测试进程没有消息循环，所以读事件的订阅者数验证退订。</summary>
    private static int SubscriberCount(object publisher, string eventName)
    {
        var field = publisher.GetType().GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"{publisher.GetType().Name}.{eventName} 的事件字段变了，需要同步这里");
        return (field.GetValue(publisher) as Delegate)?.GetInvocationList().Length ?? 0;
    }
}
