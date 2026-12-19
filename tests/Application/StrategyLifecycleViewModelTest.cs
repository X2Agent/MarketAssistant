using System.Text.Json;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels.Trading;
using Moq;

namespace TestMarketAssistant.Application;

/// <summary>
/// 策略启停与本环境引擎（MarketMonitor）的联动：没有「自动交易」总开关，
/// 启用 / 创建策略会拉起引擎（实盘需确认），暂停或删除最后一条运行中的策略会停掉引擎，
/// 应用重启后运行中的策略不会自动恢复，由策略区的提示条让用户确认。
/// </summary>
[TestClass]
public sealed class StrategyLifecycleViewModelTest
{
    private static readonly TradingEnvironment LiveEnvironment = new(TradingVenue.Okx, TradingMode.LiveFutures);

    // ---------- 启用：先让引擎运行，再标记为运行中 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_WhenEngineIsStopped_ShouldStartItBeforeMarkingTheStrategyRunning()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        var engineRunningWhenMarkedActive = false;
        strategyService.Setup(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), StrategyStatus.Active, It.IsAny<CancellationToken>()))
            .Callback(() => engineRunningWhenMarkedActive = monitor.Object.IsRunning)
            .Returns(Task.CompletedTask);
        var strategy = PausedStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.IsTrue(engineRunningWhenMarkedActive, "引擎要先运行起来再标记为运行中，否则启动失败会留下一条没人执行的运行中策略");
        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        monitor.Verify(m => m.StartAsync(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_InLiveEnvironment_UserDeclines_ShouldStartNothingAndKeepTheStrategyPaused()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        var strategy = PausedStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        VerifyStartConfirmationAsked(dialog, Times.Once());
        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        monitor.Verify(m => m.StartAsync(), Times.Never);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_InLiveEnvironment_UserConfirms_ShouldStartTheEngineAndMarkTheStrategyRunning()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: true);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        var strategy = PausedStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        VerifyStartConfirmationAsked(dialog, Times.Once());
        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        monitor.Verify(m => m.StartAsync(), Times.Once);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                strategy.Id, StrategyStatus.Active, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_WhenEngineIsAlreadyRunning_ShouldNeitherConfirmNorStartAgain()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: true);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        var strategy = PausedStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        VerifyNoConfirmationAsked(dialog);
        Assert.AreEqual(StrategyStatus.Active, strategy.Status, "引擎已在运行，启用单条策略不再重复确认");
        monitor.Verify(m => m.StartAsync(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_InLiveEnvironment_ShadowAiStrategyAlone_ShouldStartWithoutConfirmation()
    {
        // 影子模式的 AI 策略只记录不下真单：引擎里没有会下真单的策略时，实盘环境也不需要确认
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        var strategy = ShadowAiStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        VerifyNoConfirmationAsked(dialog);
        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        monitor.Verify(m => m.StartAsync(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_InLiveEnvironment_ShadowAiStrategyWithDormantRealStrategy_ShouldConfirm()
    {
        // 引擎一启动，重启前就标为运行中的真单策略也会一起开始执行，所以启动前必须确认
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        SetRunningStrategiesInStore(strategyService, RunningStrategy());
        var strategy = ShadowAiStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        VerifyStartConfirmationAsked(dialog, Times.Once());
        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        monitor.Verify(m => m.StartAsync(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Enable_DuringEmergencyStop_ShouldRefuseAndLeaveTheStrategyPaused()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor(startRefused: true);
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        var strategy = PausedStrategy();
        viewModel.Strategies.Add(strategy);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => viewModel.ToggleStrategyCommand.ExecuteAsync(strategy));

        StringAssert.Contains(exception.Message, "紧急停止");
        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---------- 暂停与删除：最后一条运行中的策略走后，引擎随之停止 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Pause_LastRunningStrategy_ShouldStopTheEngineWithoutConfirmation()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: true);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        var strategy = RunningStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        monitor.Verify(m => m.TryStopAsync(), Times.Once);
        VerifyNoConfirmationAsked(dialog);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Pause_WhenOtherStrategiesStillRun_ShouldKeepTheEngineRunning()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: true);
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        // 库里还有一条运行中的策略，哪怕它不在本页列表里（AI 执行器在页面加载之后新建的追踪止损伴随策略就是这样）
        SetRunningStrategiesInStore(strategyService, RunningStrategy("SOLUSDT"));
        var strategy = RunningStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        monitor.Verify(m => m.TryStopAsync(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Pause_WhenEngineIsNotRunning_ShouldNotTouchTheEngine()
    {
        // 重启后引擎是关的：暂停一条遗留的「运行中」策略只改状态
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: false);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        var strategy = RunningStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        monitor.Verify(m => m.TryStopAsync(), Times.Never);
        monitor.Verify(m => m.StartAsync(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Delete_LastRunningStrategy_ShouldStopTheEngine()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: true);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: true).Object, monitor: monitor);
        using var disposable = viewModel;
        var strategy = RunningStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.DeleteStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(0, viewModel.Strategies.Count);
        monitor.Verify(m => m.TryStopAsync(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Delete_WhenAnotherStrategyStillRuns_ShouldKeepTheEngineRunning()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor(isRunning: true);
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: true).Object, monitor: monitor);
        using var disposable = viewModel;
        SetRunningStrategiesInStore(strategyService, RunningStrategy("SOLUSDT"));
        var strategy = RunningStrategy();
        viewModel.Strategies.Add(strategy);

        await viewModel.DeleteStrategyCommand.ExecuteAsync(strategy);

        monitor.Verify(m => m.TryStopAsync(), Times.Never);
    }

    // ---------- 创建：先让引擎运行再落库，实盘只确认一次 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Create_ShouldStartTheEngineBeforeSavingTheStrategy()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        var engineRunningWhenSaved = false;
        strategyService.Setup(s => s.SaveStrategyAsync(It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()))
            .Callback(() => engineRunningWhenSaved = monitor.Object.IsRunning)
            .Returns(Task.CompletedTask);
        StrategyConfigViewModelTest.FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.IsTrue(engineRunningWhenSaved, viewModel.ValidationError);
        Assert.AreEqual(1, viewModel.Strategies.Count);
        monitor.Verify(m => m.StartAsync(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Create_DuringEmergencyStop_ShouldRefuseWithoutSaving()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor(startRefused: true);
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        StrategyConfigViewModelTest.FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "紧急停止");
        Assert.AreEqual(0, viewModel.Strategies.Count);
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Create_InLiveEnvironment_ShouldConfirmOnlyOnceEvenThoughItStartsTheEngine()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: true);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        StrategyConfigViewModelTest.FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowConfirmationAsync(
                "在实盘环境创建策略",
                It.Is<string>(message => message.Contains("立即启动") && message.Contains("真实资金")),
                "创建策略", "取消", It.IsAny<CancellationToken>(), It.IsAny<bool>(), true),
            Times.Once);
        dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Once);
        monitor.Verify(m => m.StartAsync(), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Create_InLiveEnvironmentWithDormantStrategies_ShouldTellTheUserTheyStartTogether()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var dataService = StrategyConfigViewModelTest.CreateDataService();
        dataService.Setup(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([RunningStrategy()]);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, dataService, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        StrategyConfigViewModelTest.FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowConfirmationAsync(
                "在实盘环境创建策略",
                It.Is<string>(message => message.Contains("另有 1 条标记为运行中的策略尚未恢复")),
                "创建策略", "取消", It.IsAny<CancellationToken>(), It.IsAny<bool>(), true),
            Times.Once);
        monitor.Verify(m => m.StartAsync(), Times.Never);
    }

    // ---------- 应用重启后：运行中的策略不自动恢复，由提示条让用户确认 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public void PendingResume_StrategiesMarkedRunningWhileEngineIsStopped_ShouldBeCounted()
    {
        var dataService = StrategyConfigViewModelTest.CreateDataService();
        dataService.Setup(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([RunningStrategy(), PausedStrategy(), RunningStrategy("SOLUSDT")]);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(dataService: dataService);
        using var disposable = viewModel;

        Assert.AreEqual(2, viewModel.PendingResumeCount);
        Assert.IsTrue(viewModel.HasPendingResume);
        StringAssert.Contains(viewModel.PendingResumeMessage, "有 2 条策略");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PendingResume_WhenEngineIsRunning_ShouldBeEmpty()
    {
        var dataService = StrategyConfigViewModelTest.CreateDataService();
        dataService.Setup(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([RunningStrategy()]);
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel(
            dataService: dataService, monitor: StrategyConfigViewModelTest.CreateMonitor(isRunning: true));
        using var disposable = viewModel;

        Assert.AreEqual(0, viewModel.PendingResumeCount);
        Assert.IsFalse(viewModel.HasPendingResume);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PendingResume_WhenTheListChanges_ShouldNotifyTheBanner()
    {
        var (viewModel, _) = StrategyConfigViewModelTest.CreateViewModel();
        using var disposable = viewModel;
        var changedProperties = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        viewModel.Strategies.Add(RunningStrategy());

        CollectionAssert.Contains(changedProperties, nameof(StrategyConfigViewModel.HasPendingResume));
        Assert.IsTrue(viewModel.HasPendingResume);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResumeRunning_ShouldStartTheEngineWithoutChangingAnyStrategyStatus()
    {
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        SetRunningStrategiesInStore(strategyService, RunningStrategy());

        await viewModel.ResumeRunningCommand.ExecuteAsync(null);

        monitor.Verify(m => m.StartAsync(), Times.Once);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ResumeRunning_InLiveEnvironment_UserDeclines_ShouldKeepTheEngineStopped()
    {
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var monitor = StrategyConfigViewModelTest.CreateMonitor();
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, environment: LiveEnvironment, monitor: monitor);
        using var disposable = viewModel;
        SetRunningStrategiesInStore(strategyService, RunningStrategy());

        await viewModel.ResumeRunningCommand.ExecuteAsync(null);

        VerifyStartConfirmationAsked(dialog, Times.Once());
        monitor.Verify(m => m.StartAsync(), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PauseAll_ShouldPauseEveryRunningStrategyWithoutConfirmationAndClearTheBanner()
    {
        var first = RunningStrategy("BTCUSDT");
        var second = RunningStrategy("SOLUSDT");
        var dataService = StrategyConfigViewModelTest.CreateDataService();
        dataService.SetupSequence(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, second])
            .ReturnsAsync([PausedCopyOf(first), PausedCopyOf(second)]);
        var dialog = StrategyConfigViewModelTest.CreateConfirmationDialog(confirmed: false);
        var (viewModel, strategyService) = StrategyConfigViewModelTest.CreateViewModel(
            dialog.Object, dataService, environment: LiveEnvironment);
        using var disposable = viewModel;
        SetRunningStrategiesInStore(strategyService, first, second);
        Assert.AreEqual(2, viewModel.PendingResumeCount, "重启后两条策略仍标记为运行中");

        await viewModel.PauseAllCommand.ExecuteAsync(null);

        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                first.Id, StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                second.Id, StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoConfirmationAsked(dialog);
        Assert.AreEqual(0, viewModel.PendingResumeCount);
        Assert.IsFalse(viewModel.HasPendingResume);
    }

    private static TradingStrategy PausedStrategy(string symbol = "BTCUSDT") =>
        new() { Symbol = symbol, Type = StrategyType.StopLoss, Status = StrategyStatus.Paused };

    private static TradingStrategy RunningStrategy(string symbol = "ETHUSDT") =>
        new() { Symbol = symbol, Type = StrategyType.StopLoss, Status = StrategyStatus.Active };

    private static TradingStrategy PausedCopyOf(TradingStrategy strategy) =>
        new() { Id = strategy.Id, Symbol = strategy.Symbol, Type = strategy.Type, Status = StrategyStatus.Paused };

    private static TradingStrategy ShadowAiStrategy() => new()
    {
        Symbol = "BTCUSDT",
        Type = StrategyType.AISignal,
        Status = StrategyStatus.Paused,
        CustomParams = JsonSerializer.Serialize(new AISignalParams { ShadowMode = true })
    };

    /// <summary>模拟库里当前运行中的策略：引擎启动、停止判断与确认文案都以它为准，而不是本页列表。</summary>
    private static void SetRunningStrategiesInStore(Mock<TradingStrategyService> strategyService, params TradingStrategy[] strategies) =>
        strategyService.Setup(s => s.GetStrategiesByStatusAsync(StrategyStatus.Active, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. strategies]);

    private static void VerifyStartConfirmationAsked(Mock<IDialogService> dialog, Times times) =>
        dialog.Verify(d => d.ShowConfirmationAsync(
                "在实盘环境启动策略",
                It.Is<string>(message => message.Contains("OKX 实盘合约") && message.Contains("真实账户")),
                "启动策略", "取消", It.IsAny<CancellationToken>(), true, true),
            times);

    private static void VerifyNoConfirmationAsked(Mock<IDialogService> dialog) =>
        dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
}
