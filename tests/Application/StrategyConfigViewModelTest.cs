using System.Text.Json;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class StrategyConfigViewModelTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_EnvironmentNotConfigured_ShouldShowActionableErrorAndSkipMonitorAndSave()
    {
        var monitor = CreateMonitor();
        var (viewModel, strategyService) = CreateViewModel(monitor: monitor, isConfigured: false);
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, viewModel.EnvironmentDisplayName);
        StringAssert.Contains(viewModel.ValidationError, "交易所接入");
        monitor.Verify(m => m.StartAsync(), Times.Never);
        strategyService.Verify(s => s.SaveStrategyAsync(
            It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_WhenCredentialsWereAddedAfterPageOpened_ShouldAllowCreation()
    {
        var configured = false;
        var monitor = CreateMonitor();
        var (viewModel, strategyService) = CreateViewModel(
            monitor: monitor,
            isConfigured: false,
            isConfiguredProvider: () => configured);
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);
        Assert.IsFalse(string.IsNullOrEmpty(viewModel.ValidationError));

        configured = true;
        viewModel.ValidationError = string.Empty;
        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.AreEqual(string.Empty, viewModel.ValidationError);
        monitor.Verify(m => m.StartAsync(), Times.Once);
        strategyService.Verify(s => s.SaveStrategyAsync(
            It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_MonitorReadinessFails_ShouldShowErrorInFormWithoutSaving()
    {
        var monitor = CreateMonitor();
        monitor.Setup(m => m.StartAsync()).ThrowsAsync(new FriendlyException("Binance Futures Testnet API Key 未配置"));
        var (viewModel, strategyService) = CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "API Key 未配置");
        strategyService.Verify(s => s.SaveStrategyAsync(
            It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_SymbolNotInExchangeList_ShouldRejectWithoutStartingMonitor()
    {
        var monitor = CreateMonitor();
        var (viewModel, strategyService) = CreateViewModel(monitor: monitor);
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "NOTLISTEDUSDT";
        viewModel.DcaAmountPerInterval = "100";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "请从当前交易所支持的交易对中选择");
        monitor.Verify(m => m.StartAsync(), Times.Never);
        strategyService.Verify(s => s.SaveStrategyAsync(
            It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_SelectedExchangeSymbol_ShouldSaveThatExactSymbol()
    {
        var (viewModel, strategyService) = CreateViewModel();
        using var disposable = viewModel;
        TradingStrategy? saved = null;
        strategyService.Setup(s => s.SaveStrategyAsync(It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()))
            .Callback<TradingStrategy, CancellationToken>((strategy, _) => saved = strategy)
            .Returns(Task.CompletedTask);
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "ETHUSDT";
        viewModel.DcaAmountPerInterval = "100";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.IsNotNull(saved, viewModel.ValidationError);
        Assert.AreEqual("ETHUSDT", saved.Symbol);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task LoadTradingSymbols_Failure_ShouldExposeRetryableErrorInsteadOfEmptySuccess()
    {
        var instruments = new Mock<IExchangeInstruments>();
        instruments.Setup(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("exchange unavailable"));
        var (viewModel, _) = CreateViewModel(instruments: instruments.Object);
        using var disposable = viewModel;

        await viewModel.RetryLoadTradingSymbolsCommand.ExecuteAsync(null);

        Assert.IsNotEmpty(viewModel.SymbolLoadError);
        Assert.IsEmpty(viewModel.TradingSymbols);
        Assert.IsTrue(viewModel.RetryLoadTradingSymbolsCommand.CanExecute(null));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task LoadTradingSymbols_EmptyResult_ShouldShowEmptyStateWithoutError()
    {
        var instruments = new Mock<IExchangeInstruments>();
        instruments.Setup(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var (viewModel, _) = CreateViewModel(instruments: instruments.Object);
        using var disposable = viewModel;

        await viewModel.RetryLoadTradingSymbolsCommand.ExecuteAsync(null);

        Assert.AreEqual(string.Empty, viewModel.SymbolLoadError);
        Assert.IsEmpty(viewModel.TradingSymbols);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GenerateGridRange_SymbolNotInExchangeList_ShouldRejectBeforeFetchingPrice()
    {
        var (viewModel, _) = CreateViewModel();
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.Grid;
        viewModel.NewSymbol = "NOTLISTEDUSDT";
        viewModel.GridQuantityPerGrid = "1";

        await viewModel.GenerateGridRangeCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "请从当前交易所支持的交易对中选择");
        Assert.AreEqual(string.Empty, viewModel.GridUpperPrice);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FilterTradingSymbols_ShouldMatchCaseInsensitivelyWithoutReloading()
    {
        var instruments = new Mock<IExchangeInstruments>();
        instruments.Setup(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["BTCUSDT", "ETHUSDT"]);
        var (viewModel, _) = CreateViewModel(instruments: instruments.Object);
        using var disposable = viewModel;
        await viewModel.RetryLoadTradingSymbolsCommand.ExecuteAsync(null);

        viewModel.NewSymbol = "eth";

        CollectionAssert.AreEqual(viewModel.TradingSymbols.Where(s => s.Contains("eth", StringComparison.OrdinalIgnoreCase)).ToList(),
            viewModel.FilteredTradingSymbols);
        instruments.Verify(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateDcaStrategy_InvalidStopLoss_ShouldRejectInsteadOfDisablingGuardrail()
    {
        var (viewModel, strategyService) = CreateViewModel();
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";
        viewModel.DcaStopLossPercent = "not-a-number";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "非空数值参数");
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateDcaStrategy_BlankOptionalFields_ShouldUseDefaultsAndSave()
    {
        var (viewModel, strategyService) = CreateViewModel();
        using var disposable = viewModel;
        TradingStrategy? saved = null;
        strategyService.Setup(s => s.SaveStrategyAsync(It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()))
            .Callback<TradingStrategy, CancellationToken>((strategy, _) => saved = strategy)
            .Returns(Task.CompletedTask);
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";
        viewModel.DcaIntervalSeconds = " ";
        viewModel.DcaMaxBuyPrice = string.Empty;
        viewModel.DcaDoubleBuyBelowPrice = string.Empty;
        viewModel.DcaTakeProfitPercent = string.Empty;
        viewModel.DcaStopLossPercent = string.Empty;

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.IsNotNull(saved, viewModel.ValidationError);
        var parameters = JsonSerializer.Deserialize<DCAParams>(saved!.CustomParams!);
        Assert.IsNotNull(parameters);
        Assert.AreEqual(86400, parameters!.IntervalSeconds);
        Assert.AreEqual(0m, parameters.MaxBuyPrice);
        Assert.AreEqual(0m, parameters.DoubleBuyBelowPrice);
        Assert.AreEqual(0m, parameters.TakeProfitPercent);
        Assert.AreEqual(0m, parameters.StopLossPercent);
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateGridStrategy_InvalidGuardrail_ShouldRejectWithoutSaving()
    {
        var (viewModel, strategyService) = CreateViewModel();
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.Grid;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.GridUpperPrice = "120";
        viewModel.GridLowerPrice = "100";
        viewModel.GridCount = "10";
        viewModel.GridQuantityPerGrid = "1";
        viewModel.GridStopLossPrice = "invalid";

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "非空数值参数");
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(PriceKind.Last, "触发条件按成交价判断")]
    [DataRow(PriceKind.Mid, "触发条件按买卖盘中间价判断")]
    public void PriceKindHint_ShouldTellWhichPriceTheEnvironmentTriggersOn(PriceKind priceKind, string expected)
    {
        var (viewModel, _) = CreateViewModel(priceKind: priceKind);
        using var disposable = viewModel;

        Assert.AreEqual(expected, viewModel.PriceKindHint);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task DeleteStrategy_UserCancels_ShouldKeepStrategyAndSkipDeletion()
    {
        var dialog = CreateConfirmationDialog(confirmed: false);
        var (viewModel, strategyService) = CreateViewModel(dialog.Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.StopLoss };
        viewModel.Strategies.Add(strategy);

        await viewModel.DeleteStrategyCommand.ExecuteAsync(strategy);

        CollectionAssert.Contains(viewModel.Strategies, strategy);
        strategyService.Verify(s => s.DeleteStrategyAsync(
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task DeleteStrategy_UserConfirms_ShouldWarnAboutConditionOrdersThenDelete()
    {
        var dialog = CreateConfirmationDialog(confirmed: true);
        var (viewModel, strategyService) = CreateViewModel(dialog.Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.StopLoss };
        viewModel.Strategies.Add(strategy);

        await viewModel.DeleteStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(0, viewModel.Strategies.Count);
        strategyService.Verify(s => s.DeleteStrategyAsync(
                strategy.Id, It.IsAny<CancellationToken>()), Times.Once);
        dialog.Verify(d => d.ShowConfirmationAsync(
                "删除策略",
                It.Is<string>(message => message.Contains("BTCUSDT · 止损") && message.Contains("条件单")),
                "删除",
                "取消",
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>(),
                true),
            Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ReloadStrategies_ShouldRefreshTheListWithoutTouchingUnsavedRiskSettings()
    {
        var dataService = CreateDataService();
        dataService.SetupSequence(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TradingStrategy { Id = "s1", Symbol = "BTCUSDT", Status = StrategyStatus.Active }])
            .ReturnsAsync([new TradingStrategy { Id = "s1", Symbol = "BTCUSDT", Status = StrategyStatus.Paused }]);
        var (viewModel, _) = CreateViewModel(dataService: dataService);
        using var disposable = viewModel;
        Assert.AreEqual(StrategyStatus.Active, viewModel.Strategies.Single().Status, "首次加载读到运行中的策略");
        viewModel.RiskConfig.MaxDailyLossPercent = 7;

        await viewModel.ReloadStrategiesCommand.ExecuteAsync(null);

        Assert.AreEqual(StrategyStatus.Paused, viewModel.Strategies.Single().Status, "紧急停止后列表要读到被暂停的状态");
        Assert.AreEqual(7m, viewModel.RiskConfig.MaxDailyLossPercent, "只重读策略列表，不能冲掉尚未保存的风险设置");
        dataService.Verify(s => s.LoadRiskConfigAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---------- AI 影子战绩：策略原地新建 / 启停 / 删除后要跟着重读 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_ShouldRefreshTheAiStrategyRecords()
    {
        var (viewModel, strategyService) = CreateViewModel(trackRecordService: TrackRecordWithAiStrategyAfterFirstLoad().Object);
        using var disposable = viewModel;
        strategyService.Setup(s => s.SaveStrategyAsync(It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";
        Assert.IsFalse(viewModel.HasAiStrategies, "首次加载时还没有 AI 策略");

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.AreEqual(1, viewModel.Strategies.Count, viewModel.ValidationError);
        Assert.IsTrue(viewModel.HasAiStrategies, "新建会改变 AI 影子战绩的口径，要原地重读，不能等下次切页");
        Assert.HasCount(1, viewModel.AiStrategies);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_ShouldRefreshTheAiStrategyRecords()
    {
        var (viewModel, _) = CreateViewModel(trackRecordService: TrackRecordWithAiStrategyAfterFirstLoad().Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.StopLoss, Status = StrategyStatus.Paused };
        viewModel.Strategies.Add(strategy);
        Assert.IsFalse(viewModel.HasAiStrategies, "首次加载时还没有 AI 策略");

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        Assert.IsTrue(viewModel.HasAiStrategies, "启停会改变 AI 影子战绩里的策略状态，要原地重读");
        Assert.HasCount(1, viewModel.AiStrategies);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task DeleteStrategy_ShouldRefreshTheAiStrategyRecords()
    {
        var (viewModel, _) = CreateViewModel(
            CreateConfirmationDialog(confirmed: true).Object, trackRecordService: TrackRecordWithAiStrategyAfterFirstLoad().Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.StopLoss };
        viewModel.Strategies.Add(strategy);
        Assert.IsFalse(viewModel.HasAiStrategies, "首次加载时还没有 AI 策略");

        await viewModel.DeleteStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(0, viewModel.Strategies.Count);
        Assert.IsTrue(viewModel.HasAiStrategies, "删除会改变 AI 影子战绩的口径，要原地重读");
        Assert.HasCount(1, viewModel.AiStrategies);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_WhenReadingTheAiRecordsFails_ShouldStillToggleAndReportTheErrorInPlace()
    {
        var trackRecord = CreateTrackRecordService();
        trackRecord.SetupSequence(service => service.GetAiStrategyRecordsAsync(It.IsAny<TradingEnvironment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ThrowsAsync(new InvalidOperationException("影子战绩读取失败"));
        var (viewModel, _) = CreateViewModel(trackRecordService: trackRecord.Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.StopLoss, Status = StrategyStatus.Paused };
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Active, strategy.Status, "战绩读取失败不能让已经成功的启停看上去失败");
        Assert.IsTrue(viewModel.HasAiStrategyError, "读取失败只在 AI 战绩自己的位置报错，不当成「没有 AI 策略」");
    }

    // ---------- 风控分段：保存反馈 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveRiskConfig_ShouldSaveCurrentValuesTellTheUserAndRaiseRiskConfigSaved()
    {
        var dataService = CreateDataService();
        dataService.Setup(s => s.SaveRiskConfigAsync(It.IsAny<RiskConfig>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var notification = new Mock<INotificationService>();
        var (viewModel, _) = CreateViewModel(dataService: dataService, notificationService: notification.Object);
        using var disposable = viewModel;
        var savedCount = 0;
        viewModel.RiskConfigSaved += () => savedCount++;
        viewModel.RiskConfig.MaxDailyLossPercent = 7;

        await viewModel.SaveRiskConfigCommand.ExecuteAsync(null);

        dataService.Verify(
            s => s.SaveRiskConfigAsync(It.Is<RiskConfig>(config => config.MaxDailyLossPercent == 7m), It.IsAny<CancellationToken>()),
            Times.Once);
        notification.Verify(n => n.ShowSuccess("风控设置已保存，下一笔订单起生效", It.IsAny<int>()), Times.Once);
        Assert.AreEqual(1, savedCount, "交易台靠它刷新交易监控，状态条的上限与变色阈值才跟着新限额走");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveRiskConfig_WhenSavingFails_ShouldNotClaimSuccessOrRaiseRiskConfigSaved()
    {
        var dataService = CreateDataService();
        dataService.Setup(s => s.SaveRiskConfigAsync(It.IsAny<RiskConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("磁盘已满"));
        var notification = new Mock<INotificationService>();
        var (viewModel, _) = CreateViewModel(dataService: dataService, notificationService: notification.Object);
        using var disposable = viewModel;
        var savedCount = 0;
        viewModel.RiskConfigSaved += () => savedCount++;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => viewModel.SaveRiskConfigCommand.ExecuteAsync(null));

        notification.Verify(n => n.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.AreEqual(0, savedCount, "没保存成功就不能通知交易台刷新，更不能提示已保存");
    }

    // ---------- 实盘环境创建策略的二次确认 ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_InLiveEnvironment_UserDeclines_ShouldNotSave()
    {
        var dialog = CreateConfirmationDialog(confirmed: false);
        var (viewModel, strategyService) = CreateViewModel(
            dialog.Object, environment: new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures));
        using var disposable = viewModel;
        FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowConfirmationAsync(
                "在实盘环境创建策略",
                It.Is<string>(message => message.Contains("OKX 实盘合约")),
                "创建策略", "取消", It.IsAny<CancellationToken>(), It.IsAny<bool>(), true),
            Times.Once);
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_InLiveEnvironment_UserConfirms_ShouldSave()
    {
        var dialog = CreateConfirmationDialog(confirmed: true);
        var (viewModel, strategyService) = CreateViewModel(
            dialog.Object, environment: new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures));
        using var disposable = viewModel;
        FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateStrategy_InTestnetEnvironment_ShouldSaveWithoutConfirmation()
    {
        var dialog = CreateConfirmationDialog(confirmed: false);
        var (viewModel, strategyService) = CreateViewModel(
            dialog.Object, environment: new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet));
        using var disposable = viewModel;
        FillDcaForm(viewModel);

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateShadowAiStrategy_InLiveEnvironment_ShouldSaveWithoutConfirmation()
    {
        // 影子模式的 AI 策略只记录不下真单，实盘环境里创建它不需要二次确认
        var dialog = CreateConfirmationDialog(confirmed: false);
        var (viewModel, strategyService) = CreateViewModel(
            dialog.Object, environment: new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveSpot));
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.AISmart;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.AiBudgetUsdt = "100";
        viewModel.AiShadowMode = true;

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    internal static void FillDcaForm(StrategyConfigViewModel viewModel)
    {
        viewModel.SelectedScenario = ScenarioKind.DCA;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.DcaAmountPerInterval = "100";
    }
    // ---------- 追踪止损的场所能力闸门（第一道：创建与启动处） ----------

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateAiStrategy_TrailingExitOnVenueWithoutSupport_ShouldRejectWithoutSaving()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.AISmart;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.AiBudgetUsdt = "100";
        viewModel.IsAiTrailingExit = true;

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        StringAssert.Contains(viewModel.ValidationError, "OKX 暂不支持交易所侧追踪止损");
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CreateAiStrategy_FixedExitOnVenueWithoutSupport_ShouldStillSave()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.AISmart;
        viewModel.NewSymbol = "BTCUSDT";
        viewModel.AiBudgetUsdt = "100";
        viewModel.IsAiTrailingExit = false;

        await viewModel.CreateStrategyCommand.ExecuteAsync(null);

        Assert.AreEqual(string.Empty, viewModel.ValidationError, "闸门只拦追踪出场，固定止盈止损不受场所能力影响");
        strategyService.Verify(s => s.SaveStrategyAsync(
                It.IsAny<TradingStrategy>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(false, DisplayName = "场所不支持：激进档预设不预选追踪出场")]
    [DataRow(true, DisplayName = "场所支持：激进档预设默认追踪出场")]
    public void AggressiveAiPreset_ShouldPreselectTrailingExitOnlyWhenVenueSupportsIt(bool supportsTrailingStop)
    {
        var (viewModel, _) = CreateViewModel(exchangeClient: CreateExchangeClient(supportsTrailingStop).Object);
        using var disposable = viewModel;
        viewModel.SelectedScenario = ScenarioKind.AISmart;

        viewModel.SelectedProfile = RiskProfile.Aggressive;

        Assert.AreEqual(supportsTrailingStop, viewModel.IsAiTrailingExit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_TrailingStopOnVenueWithoutSupport_ShouldRefuseToStart()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.TrailingStop, Status = StrategyStatus.Paused };
        viewModel.Strategies.Add(strategy);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => viewModel.ToggleStrategyCommand.ExecuteAsync(strategy));

        StringAssert.Contains(exception.Message, "OKX 暂不支持交易所侧追踪止损");
        Assert.AreEqual(StrategyStatus.Paused, strategy.Status);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_AiStrategyWithTrailingExitOnVenueWithoutSupport_ShouldRefuseToStart()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        var strategy = new TradingStrategy
        {
            Symbol = "BTCUSDT",
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Paused,
            CustomParams = JsonSerializer.Serialize(new AISignalParams { ExitStyle = "TrailingStop" })
        };
        viewModel.Strategies.Add(strategy);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => viewModel.ToggleStrategyCommand.ExecuteAsync(strategy));

        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                It.IsAny<string>(), It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_FixedExitAiStrategyOnVenueWithoutSupport_ShouldStart()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        var strategy = new TradingStrategy
        {
            Symbol = "BTCUSDT",
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Paused,
            CustomParams = JsonSerializer.Serialize(new AISignalParams { ExitStyle = "FixedStop" })
        };
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                strategy.Id, StrategyStatus.Active, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_TrailingStopOnVenueWithSupport_ShouldStart()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClient: CreateExchangeClient(supportsTrailingStop: true).Object);
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.TrailingStop, Status = StrategyStatus.Paused };
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Active, strategy.Status);
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                strategy.Id, StrategyStatus.Active, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ToggleStrategy_PausingTrailingStopOnVenueWithoutSupport_ShouldStillBeAllowed()
    {
        var (viewModel, strategyService) = CreateViewModel(exchangeClientMock: CreateExchangeClient(supportsTrailingStop: false));
        using var disposable = viewModel;
        var strategy = new TradingStrategy { Symbol = "BTCUSDT", Type = StrategyType.TrailingStop, Status = StrategyStatus.Active };
        viewModel.Strategies.Add(strategy);

        await viewModel.ToggleStrategyCommand.ExecuteAsync(strategy);

        Assert.AreEqual(StrategyStatus.Paused, strategy.Status, "切到不支持的场所后，用户仍可以暂停遗留的追踪止损策略");
        strategyService.Verify(s => s.UpdateStrategyStatusAsync(
                strategy.Id, StrategyStatus.Paused, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Mock<IExchangeClient> CreateExchangeClient(bool supportsTrailingStop)
    {
        var client = new Mock<IExchangeClient>();
        client.SetupGet(c => c.ExchangeName).Returns("OKX");
        client.SetupGet(c => c.SupportsTrailingStop).Returns(supportsTrailingStop);
        return client;
    }

    /// <summary>
    /// 有状态的引擎替身：StartAsync 让它进入运行，StopAsync / TryStopAsync 让它停止。
    /// <paramref name="startRefused"/> 模拟紧急停止期间真实的 StartAsync——不抛异常也不启动。
    /// </summary>
    internal static Mock<MarketMonitor> CreateMonitor(
        PriceKind priceKind = PriceKind.Last, bool isRunning = false, bool startRefused = false)
    {
        var monitor = new Mock<MarketMonitor>();
        var running = isRunning;
        monitor.SetupGet(m => m.IsRunning).Returns(() => running);
        monitor.SetupGet(m => m.PriceKind).Returns(priceKind);
        monitor.Setup(m => m.StartAsync())
            .Callback(() => running |= !startRefused)
            .Returns(Task.CompletedTask);
        monitor.Setup(m => m.TryStopAsync())
            .Callback(() => running = false)
            .ReturnsAsync(true);
        return monitor;
    }

    internal static Mock<IDialogService> CreateConfirmationDialog(bool confirmed)
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(confirmed);
        return dialog;
    }

    internal static Mock<TradingDataService> CreateDataService()
    {
        var dataService = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        dataService.Setup(s => s.LoadRiskConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RiskConfig { MinOrderAmount = 0 });
        dataService.Setup(s => s.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return dataService;
    }

    internal static (StrategyConfigViewModel ViewModel, Mock<TradingStrategyService> StrategyService) CreateViewModel(
        IDialogService? dialogService = null,
        Mock<TradingDataService>? dataService = null,
        TrackRecordService? trackRecordService = null,
        IExchangeClient? exchangeClient = null,
        INotificationService? notificationService = null,
        TradingEnvironment? environment = null,
        PriceKind priceKind = PriceKind.Last,
        Mock<MarketMonitor>? monitor = null,
        bool isConfigured = true,
        Func<bool>? isConfiguredProvider = null,
        IExchangeInstruments? instruments = null,
        Mock<IExchangeClient>? exchangeClientMock = null)
    {
        dataService ??= CreateDataService();
        var strategyService = new Mock<TradingStrategyService>(null!);
        // 默认库里没有运行中的策略（启停与引擎判断都读它）；需要时由用例覆盖
        strategyService.Setup(s => s.GetStrategiesByStatusAsync(It.IsAny<StrategyStatus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => []);
        monitor ??= CreateMonitor(priceKind);
        var portfolioService = new Mock<CryptoPortfolioService>(
            null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        // TrackRecordService 在策略区只提供 AI 影子战绩这一块只读数据：默认返回空列表，
        // 需要时由用例另行 Setup，与 CryptoPortfolioService 的替身写法一致
        var trackRecord = CreateTrackRecordService();
        trackRecord.Setup(service => service.GetAiStrategyRecordsAsync(
                It.IsAny<TradingEnvironment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        if (instruments is null)
        {
            var defaultInstruments = new Mock<IExchangeInstruments>();
            defaultInstruments.Setup(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(["BTCUSDT", "ETHUSDT"]);
            instruments = defaultInstruments.Object;
        }
        var defaultExchangeClient = exchangeClientMock ?? CreateExchangeClient(supportsTrailingStop: true);
        defaultExchangeClient.As<IExchangeInstruments>()
            .Setup(i => i.GetTradableSymbolsAsync(It.IsAny<CancellationToken>()))
            .Returns(() => instruments!.GetTradableSymbolsAsync(CancellationToken.None));
        var runtimeClient = exchangeClient ?? defaultExchangeClient.Object;
        var runtime = TradingRuntimeTestKit.CreateRuntime(
            environment ?? TradingRuntimeTestKit.TestEnvironment,
            // 默认场所支持追踪止损（与币安一致），需要验证闸门的用例再传入不支持的替身
            exchangeClient: runtimeClient,
            dataService: dataService.Object,
            strategies: strategyService.Object,
            portfolio: portfolioService.Object,
            monitor: monitor.Object);
        var viewModel = new StrategyConfigViewModel(
            runtime,
            () => isConfiguredProvider?.Invoke() ?? isConfigured,
            dialogService ?? Mock.Of<IDialogService>(),
            notificationService ?? Mock.Of<INotificationService>(),
            trackRecordService ?? trackRecord.Object,
            NullLogger<StrategyConfigViewModel>.Instance);
        return (viewModel, strategyService);
    }

    private static Mock<TrackRecordService> CreateTrackRecordService() =>
        new(null!, null!, null!, null!, NullLogger<TrackRecordService>.Instance);

    /// <summary>首次加载（构造时）读不到 AI 策略、之后再读就有一条：用来证明原地操作之后确实重读过。</summary>
    private static Mock<TrackRecordService> TrackRecordWithAiStrategyAfterFirstLoad()
    {
        var record = new AiStrategyRecord(
            "BTCUSDT", StrategyStatus.Active, ShadowMode: true,
            new ShadowPerformance(null, 0, 0, 0m, 0m, null, 0m),
            new LivePromotionDecision(false, "影子样本不足", 0));
        var trackRecord = CreateTrackRecordService();
        trackRecord.SetupSequence(service => service.GetAiStrategyRecordsAsync(It.IsAny<TradingEnvironment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([record]);
        return trackRecord;
    }
}