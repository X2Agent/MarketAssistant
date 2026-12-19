using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Models;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class ApiKeyConfigViewModelTest
{
    private const string AccountAddress = "0x1111111111111111111111111111111111111111";
    private static readonly string AgentPrivateKey = "0x" + new string('2', 64);

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Clear_UserCancels_ShouldKeepCredentials()
    {
        var harness = CreateHarness(TradingMode.LiveSpot, confirmed: false);

        await harness.ViewModel.ClearCommand.ExecuteAsync(null);

        harness.CredentialStore.Verify(s => s.ClearCredentials(It.IsAny<TradingVenue>(), It.IsAny<TradingMode>()), Times.Never);
        Assert.AreEqual("api-key", harness.ViewModel.ApiKey);
        Assert.AreEqual("secret-key", harness.ViewModel.SecretKey);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Clear_LiveMode_UserConfirms_ShouldClearOnlyTheSharedLivePair()
    {
        var harness = CreateHarness(TradingMode.LiveFutures);

        await harness.ViewModel.ClearCommand.ExecuteAsync(null);

        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.LiveFutures), Times.Once);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.LiveSpot), Times.Once);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.SpotDemo), Times.Never);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.FuturesTestnet), Times.Never);
        Assert.AreEqual(string.Empty, harness.ViewModel.ApiKey);
        Assert.AreEqual(string.Empty, harness.ViewModel.SecretKey);
        VerifyDestructiveConfirmation(harness.Dialog, "清除 API 密钥", "Binance 实盘（现货 + 合约）");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Clear_SpotDemo_UserConfirms_ShouldClearOnlySpotDemo()
    {
        var harness = CreateHarness(TradingMode.SpotDemo);

        await harness.ViewModel.ClearCommand.ExecuteAsync(null);

        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.SpotDemo), Times.Once);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.FuturesTestnet), Times.Never);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.LiveSpot), Times.Never);
        harness.CredentialStore.Verify(s => s.ClearCredentials(TradingVenue.Binance, TradingMode.LiveFutures), Times.Never);
        VerifyDestructiveConfirmation(harness.Dialog, "清除 API 密钥", "Binance 现货 Demo");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Save_SpotDemo_ShouldWriteOnlySpotDemo()
    {
        var harness = CreateHarness(TradingMode.SpotDemo);
        harness.ViewModel.ApiKey = "spot-demo-key";
        harness.ViewModel.SecretKey = "spot-demo-secret";

        harness.ViewModel.SaveCommand.Execute(null);

        harness.CredentialStore.Verify(s => s.SetCredentials(
            TradingVenue.Binance, TradingMode.SpotDemo, "spot-demo-key", "spot-demo-secret"), Times.Once);
        harness.CredentialStore.Verify(s => s.SetCredentials(
            TradingVenue.Binance, TradingMode.FuturesTestnet, It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        harness.Notifications.Verify(n => n.ShowSuccess(It.Is<string>(message => message.Contains("已加密保存"))), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Save_WhenCredentialStoreThrows_ShouldNotShowSuccess()
    {
        var harness = CreateHarness(TradingMode.SpotDemo);
        harness.CredentialStore
            .Setup(s => s.SetCredentials(It.IsAny<TradingVenue>(), It.IsAny<TradingMode>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new FriendlyException("磁盘不可写"));

        Assert.ThrowsExactly<FriendlyException>(() => harness.ViewModel.SaveCommand.Execute(null));
        harness.Notifications.Verify(n => n.ShowSuccess(It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Hyperliquid_ShouldAlwaysBeOfferedWithOneCredentialStatusPerNetwork()
    {
        var harness = CreateHarness();

        CollectionAssert.AreEqual(
            new[] { TradingVenue.Binance, TradingVenue.Okx, TradingVenue.Hyperliquid }, harness.ViewModel.Venues.ToList());
        var statuses = HyperliquidStatuses(harness);
        CollectionAssert.AreEqual(
            new[] { TradingMode.LiveFutures, TradingMode.FuturesTestnet }, statuses.Select(item => item.Mode).ToList());
        Assert.IsFalse(statuses.Any(item => item.IsConfigured));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Hyperliquid_CredentialStatus_ShouldTrackEachNetworkIndependently()
    {
        var harness = CreateHarness(configureHyperliquidStore: store => store
            .Setup(s => s.Load(TradingMode.LiveFutures))
            .Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey)));

        var statuses = HyperliquidStatuses(harness).ToDictionary(item => item.Mode);

        Assert.IsTrue(statuses[TradingMode.LiveFutures].IsConfigured);
        Assert.IsFalse(statuses[TradingMode.FuturesTestnet].IsConfigured, "主网与测试网是两个账户，只配了主网不能让测试网显示已配置");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OpenWhileTheCurrentEnvironmentIsHyperliquidMainnet_ShouldPreselectItsVenueAndMode()
    {
        var harness = CreateHarness(TradingMode.LiveFutures, TradingVenue.Hyperliquid);

        Assert.AreEqual(TradingVenue.Hyperliquid, harness.ViewModel.SelectedVenue);
        Assert.AreEqual(TradingMode.LiveFutures, harness.ViewModel.SelectedMode);
        Assert.IsTrue(harness.ViewModel.IsHyperliquidSelected);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectHyperliquid_ShouldShowTheMainnetAgentFormAndLeaveExchangeApiKeysAlone()
    {
        var harness = CreateHarness();
        harness.HyperliquidStore.Setup(s => s.Load(TradingMode.LiveFutures))
            .Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey));

        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;

        Assert.IsTrue(harness.ViewModel.IsHyperliquidSelected);
        CollectionAssert.AreEqual(
            new[] { TradingMode.LiveFutures, TradingMode.FuturesTestnet }, harness.ViewModel.TradingModes.ToList());
        Assert.AreEqual(TradingMode.LiveFutures, harness.ViewModel.SelectedMode, "与 OKX 一样，非币安场所默认落在实盘合约");
        Assert.AreEqual(AccountAddress, harness.ViewModel.HyperliquidAccountAddress);
        Assert.AreEqual(AgentPrivateKey, harness.ViewModel.HyperliquidAgentPrivateKey);
        StringAssert.Contains(harness.ViewModel.ModeDescription, "Hyperliquid 主网");
        StringAssert.Contains(harness.ViewModel.ModeDescription, "USDC 按 1:1 记为 USDT");
        StringAssert.Contains(harness.ViewModel.ModeDescription, "不支持追踪止损");
        // Hyperliquid 的凭证不在交易所 API 密钥库里，读它只会得到一组与它无关的空值
        harness.CredentialStore.Verify(s => s.GetCredentials(TradingVenue.Hyperliquid, It.IsAny<TradingMode>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectHyperliquid_SwitchingNetwork_ShouldLoadThatNetworksOwnCredential()
    {
        var harness = CreateHarness();
        harness.HyperliquidStore.Setup(s => s.Load(TradingMode.LiveFutures))
            .Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey));
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;

        harness.ViewModel.SelectedMode = TradingMode.FuturesTestnet;

        Assert.AreEqual(string.Empty, harness.ViewModel.HyperliquidAccountAddress, "测试网没有配置凭证，不能显示（更不能被保存成）主网那一组");
        Assert.AreEqual(string.Empty, harness.ViewModel.HyperliquidAgentPrivateKey);
        StringAssert.Contains(harness.ViewModel.ModeDescription, "测试网");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void LiveModeWarning_ShouldTalkAboutTheAgentWalletForHyperliquidAndApiKeysForTheRest()
    {
        var harness = CreateHarness(TradingMode.LiveFutures);
        var changed = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        StringAssert.Contains(harness.ViewModel.LiveModeWarning, "API Key");

        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;

        Assert.IsTrue(harness.ViewModel.IsLiveMode);
        StringAssert.Contains(harness.ViewModel.LiveModeWarning, "Agent");
        Assert.DoesNotContain("API Key", harness.ViewModel.LiveModeWarning, "Hyperliquid 没有 API Key，沿用币安的权限提示会误导");
        CollectionAssert.Contains(changed, nameof(ApiKeyConfigViewModel.LiveModeWarning), "界面绑定的是这个属性，场所变化必须通知它");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void HyperliquidNetworkHint_ShouldNameTheNetworkOfTheSelectedMode()
    {
        var harness = CreateHarness();
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;
        var changed = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        StringAssert.Contains(harness.ViewModel.HyperliquidNetworkHint, "主网");

        harness.ViewModel.SelectedMode = TradingMode.FuturesTestnet;

        StringAssert.Contains(harness.ViewModel.HyperliquidNetworkHint, "测试网");
        CollectionAssert.Contains(changed, nameof(ApiKeyConfigViewModel.HyperliquidNetworkHint));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveFutures)]
    [DataRow(TradingMode.FuturesTestnet)]
    public void SetDefaultEnvironment_Hyperliquid_ShouldApplyTheSelectedEnvironmentWithoutAnyFeatureFlag(TradingMode mode)
    {
        var harness = CreateHarness();
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;
        harness.ViewModel.SelectedMode = mode;

        harness.ViewModel.SetDefaultEnvironmentCommand.Execute(null);

        Assert.AreEqual(
            new TradingEnvironment(TradingVenue.Hyperliquid, mode),
            harness.Environment.Environment.DefaultEnvironment);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SetDefaultEnvironment_ToLiveEnvironment_ShouldNotAskForConfirmation()
    {
        // 默认环境只决定筛选与新建策略的初值，不动任何环境里运行中的监控与订单；
        // 实盘风险由「在实盘环境启动 / 创建策略」时的确认承担
        var harness = CreateHarness(confirmed: false);
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;

        harness.ViewModel.SetDefaultEnvironmentCommand.Execute(null);

        harness.Dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
        Assert.AreEqual(
            new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures),
            harness.Environment.Environment.DefaultEnvironment);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveFutures, "Hyperliquid 实盘永续")]
    [DataRow(TradingMode.FuturesTestnet, "Hyperliquid 测试网永续")]
    public async Task SaveHyperliquid_ShouldHandTheFormToTheStoreUnderTheSelectedNetwork(TradingMode mode, string networkName)
    {
        var harness = CreateHarness();
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;
        harness.ViewModel.SelectedMode = mode;
        harness.ViewModel.HyperliquidAccountAddress = AccountAddress;
        harness.ViewModel.HyperliquidAgentPrivateKey = AgentPrivateKey;
        harness.HyperliquidStore
            .Setup(s => s.SaveAsync(mode, AccountAddress, AgentPrivateKey, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => harness.HyperliquidStore.Setup(s => s.Load(mode))
                .Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey)));

        await harness.ViewModel.SaveHyperliquidCommand.ExecuteAsync(null);

        harness.HyperliquidStore.Verify(
            s => s.SaveAsync(mode, AccountAddress, AgentPrivateKey, It.IsAny<CancellationToken>()),
            Times.Once);
        var statuses = HyperliquidStatuses(harness);
        Assert.IsTrue(statuses.Single(item => item.Mode == mode).IsConfigured);
        Assert.AreEqual(1, statuses.Count(item => item.IsConfigured), "只有保存的那个网络显示已配置");
        harness.Notifications.Verify(
            n => n.ShowSuccess(It.Is<string>(message => message.Contains(networkName)), It.IsAny<int>()),
            Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveHyperliquid_WhenTheStoreRejects_ShouldSurfaceTheReasonAndSaveNothing()
    {
        var harness = CreateHarness();
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;
        harness.HyperliquidStore
            .Setup(s => s.SaveAsync(It.IsAny<TradingMode>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("Agent 钱包尚未被主账户批准"));

        var failure = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => harness.ViewModel.SaveHyperliquidCommand.ExecuteAsync(null));

        StringAssert.Contains(failure.Message, "尚未被主账户批准");
        harness.Notifications.Verify(n => n.ShowSuccess(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.IsFalse(HyperliquidStatuses(harness).Any(item => item.IsConfigured));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ClearHyperliquid_UserCancels_ShouldKeepTheCredential()
    {
        var harness = CreateHarness(confirmed: false);
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;

        await harness.ViewModel.ClearHyperliquidCommand.ExecuteAsync(null);

        harness.HyperliquidStore.Verify(s => s.Clear(It.IsAny<TradingMode>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ClearHyperliquid_UserConfirms_ShouldClearOnlyTheSelectedNetworksCredential()
    {
        var harness = CreateHarness(configureHyperliquidStore: store =>
        {
            store.Setup(s => s.Load(TradingMode.LiveFutures)).Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey));
            store.Setup(s => s.Load(TradingMode.FuturesTestnet)).Returns(new HyperliquidCredential(AccountAddress, AgentPrivateKey));
        });
        harness.ViewModel.SelectedVenue = TradingVenue.Hyperliquid;
        harness.HyperliquidStore.Setup(s => s.Clear(TradingMode.LiveFutures))
            .Callback(() => harness.HyperliquidStore.Setup(s => s.Load(TradingMode.LiveFutures)).Returns((HyperliquidCredential?)null));

        await harness.ViewModel.ClearHyperliquidCommand.ExecuteAsync(null);

        harness.HyperliquidStore.Verify(s => s.Clear(TradingMode.LiveFutures), Times.Once);
        harness.HyperliquidStore.Verify(s => s.Clear(TradingMode.FuturesTestnet), Times.Never);
        harness.CredentialStore.Verify(s => s.ClearCredentials(It.IsAny<TradingVenue>(), It.IsAny<TradingMode>()), Times.Never);
        Assert.AreEqual(string.Empty, harness.ViewModel.HyperliquidAccountAddress);
        Assert.AreEqual(string.Empty, harness.ViewModel.HyperliquidAgentPrivateKey);
        var statuses = HyperliquidStatuses(harness).ToDictionary(item => item.Mode);
        Assert.IsFalse(statuses[TradingMode.LiveFutures].IsConfigured);
        Assert.IsTrue(statuses[TradingMode.FuturesTestnet].IsConfigured, "清除主网凭证不能连带清掉测试网的");
        VerifyDestructiveConfirmation(harness.Dialog, "清除 Hyperliquid 凭证", "主账户地址与 Agent 钱包私钥");
    }

    private static List<CredentialStatus> HyperliquidStatuses(Harness harness) =>
        [.. harness.ViewModel.CredentialStatuses.Where(item => item.Venue == TradingVenue.Hyperliquid)];

    private static void VerifyDestructiveConfirmation(Mock<IDialogService> dialog, string expectedTitle, string expectedMessagePart)
    {
        dialog.Verify(d => d.ShowConfirmationAsync(
                expectedTitle,
                It.Is<string>(message => message.Contains(expectedMessagePart)),
                "清除",
                "取消",
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>(),
                true),
            Times.Once);
    }

    /// <param name="configureHyperliquidStore">在 ViewModel 构造之前登记凭证库的应答（构造时就会读一遍各网络的配置状态）。</param>
    private static Harness CreateHarness(
        TradingMode currentMode = TradingMode.LiveSpot,
        TradingVenue currentVenue = TradingVenue.Binance,
        bool confirmed = true,
        Action<Mock<IHyperliquidCredentialStore>>? configureHyperliquidStore = null)
    {
        var environment = TradingTestEnvironment.Create(currentMode, venue: currentVenue);

        var credentialStore = new Mock<ITradingCredentialStore>();
        credentialStore.Setup(s => s.GetCredentials(It.IsAny<TradingVenue>(), It.IsAny<TradingMode>())).Returns(("api-key", "secret-key"));
        var hyperliquidStore = new Mock<IHyperliquidCredentialStore>();
        configureHyperliquidStore?.Invoke(hyperliquidStore);
        var notifications = new Mock<INotificationService>();

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(confirmed);

        var viewModel = new ApiKeyConfigViewModel(
            credentialStore.Object,
            hyperliquidStore.Object,
            environment.Environment,
            notifications.Object,
            dialog.Object,
            NullLogger<ApiKeyConfigViewModel>.Instance);
        return new Harness(viewModel, credentialStore, hyperliquidStore, dialog, notifications, environment);
    }

    private sealed record Harness(
        ApiKeyConfigViewModel ViewModel,
        Mock<ITradingCredentialStore> CredentialStore,
        Mock<IHyperliquidCredentialStore> HyperliquidStore,
        Mock<IDialogService> Dialog,
        Mock<INotificationService> Notifications,
        TradingTestEnvironment.Context Environment);
}
