using MarketAssistant.Applications.AlertCenter.Channels;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Infrastructure.Providers;
using MarketAssistant.Services;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class SettingsPageViewModelTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void PredictionMarketSelection_ShouldOnlyEnablePredictionOption()
    {
        var viewModel = CreateViewModel(new UserSetting());
        try
        {
            viewModel.IsPredictionMarket = true;

            Assert.AreEqual(MarketType.Prediction, viewModel.UserSetting.CurrentMarketType);
            Assert.IsTrue(viewModel.IsPredictionMarket);
            Assert.IsFalse(viewModel.IsAShareMarket);
            Assert.IsFalse(viewModel.IsCryptoMarket);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SelectingPredictionMarketDraft_ReplacesRolesWithPredictionRequiredRoles()
    {
        var viewModel = CreateViewModel(new UserSetting());
        try
        {
            viewModel.IsPredictionMarket = true;

            var roles = viewModel.AnalystRoles;
            Assert.IsNotNull(roles.SingleOrDefault(role => role.Id == nameof(PredictionAnalystAgent)));
            Assert.IsNotNull(roles.SingleOrDefault(role => role.Id == nameof(PredictionScanAnalystAgent)));
            Assert.IsTrue(
                roles.Where(role => role.Id is nameof(PredictionAnalystAgent) or nameof(PredictionScanAnalystAgent))
                    .All(role => role.IsRequired && role.IsEnabled));
            Assert.IsFalse(roles.Any(role => role.Id == nameof(FinancialAnalystAgent)));
            Assert.IsFalse(roles.Any(role => role.Id == nameof(CryptoMetricsAnalystAgent)));
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SwitchingDraftMarket_PreservesRoleModelEditsForOriginalMarket()
    {
        var settings = new UserSetting
        {
            ProviderId = "DeepSeek",
            CurrentMarketType = MarketType.AShare
        };
        var viewModel = CreateViewModel(settings);
        try
        {
            var role = viewModel.AnalystRoles.First(item => item.Id == nameof(FundamentalAnalystAgent));
            role.ModelIdOverride = "custom-model";

            viewModel.IsPredictionMarket = true;
            Assert.IsFalse(viewModel.AnalystRoles.Any(item => item.Id == role.Id));

            viewModel.IsAShareMarket = true;
            var restored = viewModel.AnalystRoles.Single(item => item.Id == role.Id);
            Assert.AreEqual("custom-model", restored.ModelIdOverride);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveCommand_PersistsPredictionRoleModelAssignment()
    {
        var settings = new UserSetting
        {
            ProviderId = "DeepSeek",
            CurrentMarketType = MarketType.Prediction
        };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var viewModel = CreateViewModel(settings, settingService);
        try
        {
            var role = viewModel.AnalystRoles.Single(item => item.Id == nameof(PredictionAnalystAgent));
            role.ModelIdOverride = "prediction-model";

            await viewModel.SaveCommand.ExecuteAsync(null);

            settingService.Verify(service => service.UpdateSettings(It.Is<UserSetting>(saved =>
                saved.ProviderAnalystModelIds["DeepSeek"][nameof(PredictionAnalystAgent)] == "prediction-model")),
                Times.Once);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveCommand_ShouldPersistEditedApiKeyAsDraftCopy()
    {
        var settings = new UserSetting { ProviderId = "DeepSeek" };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var viewModel = CreateViewModel(settings, settingService);
        await WaitForInitializationAsync(viewModel);
        try
        {
            viewModel.ApiKey = "test-key";
            Assert.IsFalse(settings.ProviderApiKeys.ContainsKey("DeepSeek"));

            await viewModel.SaveCommand.ExecuteAsync(null);

            settingService.Verify(service => service.UpdateSettings(It.Is<UserSetting>(saved =>
                saved.ProviderApiKeys["DeepSeek"] == "test-key")), Times.Once);
            Assert.IsFalse(settings.ProviderApiKeys.ContainsKey("DeepSeek"), "保存前编辑不应直接污染服务当前设置");
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    private static async Task WaitForInitializationAsync(SettingsPageViewModel viewModel)
    {
        for (var attempt = 0; attempt < 50 && viewModel.UserSetting.ProviderId != "DeepSeek"; attempt++)
            await Task.Delay(20);
        Assert.AreEqual("DeepSeek", viewModel.UserSetting.ProviderId);
    }

    private static SettingsPageViewModel CreateViewModel(
        UserSetting settings,
        Mock<IUserSettingService>? settingService = null)
    {
        settingService ??= new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var marketContext = new MarketContext(settingService.Object, new Mock<IServiceProvider>().Object);
        var serviceProvider = new Mock<IServiceProvider>().Object;
        return new SettingsPageViewModel(
            new Mock<INotificationService>().Object,
            settingService.Object,
            new Mock<IModelDiscoveryService>().Object,
            marketContext,
            new TradingEnvironmentService(settingService.Object, NullLogger<TradingEnvironmentService>.Instance),
            new DocumentVectorizationService(serviceProvider, NullLogger<DocumentVectorizationService>.Instance),
            new FeishuWebhookClient(new Mock<IHttpClientFactory>().Object, NullLogger<FeishuWebhookClient>.Instance),
            new UserMemoryService(NullLogger<UserMemoryService>.Instance, "unused-settings-memory;Mode=Memory;Cache=Shared"),
            new Mock<IDialogService>().Object,
            NullLogger<SettingsPageViewModel>.Instance);
    }
}
