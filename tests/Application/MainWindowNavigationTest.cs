using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using Moq;
using System.Runtime.CompilerServices;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class MainWindowNavigationTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void PredictionMarket_ShouldExposeOnlyPredictionAndGlobalNavigation()
    {
        var settings = new UserSetting { CurrentMarketType = MarketType.Prediction };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var marketContext = new MarketContext(settingService.Object, new Mock<IServiceProvider>().Object);
        var viewModel = CreateViewModel(marketContext);

        var item = Assert.ContainsSingle(viewModel.MainNavigationItems);
        Assert.AreEqual(MainNavigationKeys.Prediction, item.NavigationKey);
        Assert.AreEqual("预测市场", item.Label);
        Assert.AreEqual("预测市场", viewModel.CurrentMarketText);
        Assert.AreEqual("预测", viewModel.CurrentMarketShortText);
        Assert.IsTrue(viewModel.IsPredictionMarket);
        Assert.IsFalse(viewModel.IsAShareMarket);
        Assert.IsTrue(viewModel.BottomNavigationItems.Any(item => item.NavigationKey == MainNavigationKeys.Settings));
        Assert.IsTrue(viewModel.BottomNavigationItems.Any(item => item.NavigationKey == "About"));
        Assert.IsFalse(viewModel.MainNavigationItems.Any(item => item.NavigationKey == MainNavigationKeys.Home));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToggleMarket_ShouldCycleThroughPrediction()
    {
        var settings = new UserSetting { CurrentMarketType = MarketType.AShare };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var marketContext = new MarketContext(settingService.Object, new Mock<IServiceProvider>().Object);
        var viewModel = CreateViewModel(marketContext);

        viewModel.ToggleMarketCommand.Execute(null);
        Assert.AreEqual(MarketType.Crypto, marketContext.CurrentMarket);

        viewModel.ToggleMarketCommand.Execute(null);
        Assert.AreEqual(MarketType.Prediction, marketContext.CurrentMarket);

        viewModel.ToggleMarketCommand.Execute(null);
        Assert.AreEqual(MarketType.AShare, marketContext.CurrentMarket);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void NavigationKeys_ShouldStayStable_WhenMarketChanges()
    {
        var settings = new UserSetting { CurrentMarketType = MarketType.AShare };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var marketContext = new MarketContext(settingService.Object, new Mock<IServiceProvider>().Object);
        var viewModel = CreateViewModel(marketContext);
        var initialItems = viewModel.MainNavigationItems.ToDictionary(item => item.NavigationKey);
        Assert.AreEqual("AI选股", initialItems[MainNavigationKeys.AssetSelection].Label);
        CollectionAssert.DoesNotContain(initialItems.Keys.ToArray(), MainNavigationKeys.Trading,
            "A 股没有交易能力也没有资产数据来源，交易台入口整条隐藏");

        marketContext.SwitchMarket(MarketType.Crypto);

        var updatedItems = viewModel.MainNavigationItems.ToDictionary(item => item.NavigationKey);
        // 共同入口在切换市场时保持稳定；交易台是虚拟币市场独有的入口
        CollectionAssert.AreEquivalent(
            initialItems.Keys.ToArray(),
            updatedItems.Keys.Where(key => key != MainNavigationKeys.Trading).ToArray());
        Assert.AreEqual("AI选币", updatedItems[MainNavigationKeys.AssetSelection].Label);
        Assert.AreEqual("交易台", updatedItems[MainNavigationKeys.Trading].Title);
    }

    private static MainWindowViewModel CreateViewModel(MarketContext marketContext)
    {
        var factory = new TestPageViewModelFactory();
        var navigation = new NavigationService(factory);
        navigation.NavigateToRoot(new PlaceholderPageViewModel(), MainNavigationKeys.Home);
        return new MainWindowViewModel(
            factory,
            navigation,
            marketContext,
            new Mock<INotificationService>().Object,
            new Mock<IAlertCenterService>().Object);
    }

    private sealed class PlaceholderPageViewModel : ViewModelBase;

    private sealed class TestPageViewModelFactory : IPageViewModelFactory
    {
        public T Create<T>() where T : ViewModelBase => (T)Create(typeof(T));

        public T Create<T>(params object[] arguments) where T : ViewModelBase => (T)Create(typeof(T));

        public ViewModelBase Create(Type viewModelType) =>
            (ViewModelBase)RuntimeHelpers.GetUninitializedObject(viewModelType);
    }
}
