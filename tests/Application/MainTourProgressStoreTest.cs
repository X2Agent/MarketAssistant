using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class MainTourProgressStoreTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void IsCompleted_ShouldFollowExistingOnboardingSetting()
    {
        var settings = new UserSetting();
        var store = CreateStore(settings);

        Assert.IsFalse(store.IsCompleted(MainTourProgressStore.TourId));

        settings.OnboardingCompleted = true;

        Assert.IsTrue(store.IsCompleted(MainTourProgressStore.TourId));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void MarkCompleted_ShouldPersistOnceWithoutChangingMarketOrProvider()
    {
        var settings = new UserSetting { CurrentMarketType = MarketType.Crypto };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        settingService
            .Setup(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()))
            .Callback<Action<UserSetting>>(update => update(settings));
        var store = new MainTourProgressStore(settingService.Object);

        store.MarkCompleted(MainTourProgressStore.TourId);

        Assert.IsTrue(settings.OnboardingCompleted);
        Assert.AreEqual(MarketType.Crypto, settings.CurrentMarketType);
        settingService.Verify(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Reset_ShouldAllowReplayAndIgnoreOtherTourIds()
    {
        var settings = new UserSetting { OnboardingCompleted = true };
        var store = CreateStore(settings);

        store.Reset(MainTourProgressStore.TourId);

        Assert.IsFalse(store.IsCompleted(MainTourProgressStore.TourId));
        store.MarkCompleted("another-tour");
        Assert.IsFalse(settings.OnboardingCompleted);
    }

    private static MainTourProgressStore CreateStore(UserSetting settings)
    {
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        settingService
            .Setup(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()))
            .Callback<Action<UserSetting>>(update => update(settings));
        return new MainTourProgressStore(settingService.Object);
    }
}
