using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Trading;

[TestClass]
public sealed class TradingCredentialStoreTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void SetCredentials_WhenPersistingFails_ShouldThrowAndRestorePreviousCredentials()
    {
        using var directory = new TemporaryDirectory();
        var store = CreateStore(directory.Path);
        store.SetCredentials(TradingVenue.Binance, TradingMode.FuturesTestnet, "old-key", "old-secret");

        var credentialPath = Path.Combine(directory.Path, "trading-credentials.dat");
        File.Delete(credentialPath);
        Directory.CreateDirectory(credentialPath);

        var exception = Assert.ThrowsExactly<FriendlyException>(() =>
            store.SetCredentials(TradingVenue.Binance, TradingMode.FuturesTestnet, "new-key", "new-secret"));

        StringAssert.Contains(exception.Message, "保存");
        Assert.AreEqual(("old-key", "old-secret"),
            store.GetCredentials(TradingVenue.Binance, TradingMode.FuturesTestnet));
        Assert.IsTrue(store.IsConfigured(TradingVenue.Binance, TradingMode.FuturesTestnet));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ClearCredentials_WhenPersistingFails_ShouldRestoreCredentials()
    {
        using var directory = new TemporaryDirectory();
        var store = CreateStore(directory.Path);
        store.SetCredentials(TradingVenue.Binance, TradingMode.SpotDemo, "key", "secret");

        var credentialPath = Path.Combine(directory.Path, "trading-credentials.dat");
        File.Delete(credentialPath);
        Directory.CreateDirectory(credentialPath);

        Assert.ThrowsExactly<FriendlyException>(() =>
            store.ClearCredentials(TradingVenue.Binance, TradingMode.SpotDemo));

        Assert.AreEqual(("key", "secret"),
            store.GetCredentials(TradingVenue.Binance, TradingMode.SpotDemo));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Constructor_WhenCredentialFileCannotBeDecrypted_ShouldNotTreatItAsEmptyConfiguration()
    {
        using var directory = new TemporaryDirectory();
        var credentialPath = Path.Combine(directory.Path, "trading-credentials.dat");
        File.WriteAllBytes(credentialPath, new byte[128]);

        Assert.ThrowsExactly<FriendlyException>(() => CreateStore(directory.Path));
    }

    private static TradingCredentialStore CreateStore(string dataDirectory)
    {
        var settings = new UserSetting();
        var settingsService = new Mock<IUserSettingService>();
        settingsService.SetupGet(service => service.CurrentSetting).Returns(settings);
        return new TradingCredentialStore(settingsService.Object, NullLogger<TradingCredentialStore>.Instance, dataDirectory);
    }
}
