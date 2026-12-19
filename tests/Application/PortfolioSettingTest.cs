using System.Text.Json;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Applications.Settings;

namespace TestMarketAssistant.Application;

/// <summary>资产总览设置：旧设置文件兼容、枚举数值稳定（已落盘的数值不能变）、Clone 独立。</summary>
[TestClass]
[TestCategory("Unit")]
public class PortfolioSettingTest
{
    [TestMethod]
    public void OldSettingsFileWithoutPortfolioNode_DefaultsToCny()
    {
        var setting = JsonSerializer.Deserialize<UserSetting>("{}");

        Assert.IsNotNull(setting);
        Assert.AreEqual(PortfolioCurrency.Cny, setting.Portfolio.BaseCurrency);
    }

    [TestMethod]
    public void BaseCurrency_IsPersistedAsStableNumbers()
    {
        var usd = JsonSerializer.Deserialize<UserSetting>("""{"Portfolio":{"BaseCurrency":1}}""");

        Assert.IsNotNull(usd);
        Assert.AreEqual(PortfolioCurrency.Usd, usd.Portfolio.BaseCurrency);
        Assert.Contains("\"BaseCurrency\":1", JsonSerializer.Serialize(usd));
    }

    [TestMethod]
    public void Clone_DoesNotShareThePortfolioNodeWithTheOriginal()
    {
        var original = new UserSetting();

        var clone = original.Clone();
        clone.Portfolio.BaseCurrency = PortfolioCurrency.Usd;

        Assert.AreEqual(PortfolioCurrency.Cny, original.Portfolio.BaseCurrency);
    }

    [TestMethod]
    public void Clone_CopiesEveryPortfolioSetting()
    {
        var original = new UserSetting
        {
            Portfolio =
            {
                BaseCurrency = PortfolioCurrency.Usd
            }
        };

        var clone = original.Clone();

        Assert.AreEqual(PortfolioCurrency.Usd, clone.Portfolio.BaseCurrency);
    }

    [TestMethod]
    public void SettingsFileWithLegacyHyperliquidAddress_StillLoads()
    {
        // 手填只读地址已移除：旧设置文件里的该字段由反序列化忽略，不影响其余字段
        var loaded = JsonSerializer.Deserialize<UserSetting>(
            """{"Portfolio":{"BaseCurrency":1,"HyperliquidAddress":"0xabc"}}""");

        Assert.IsNotNull(loaded);
        Assert.AreEqual(PortfolioCurrency.Usd, loaded.Portfolio.BaseCurrency);
    }
}
