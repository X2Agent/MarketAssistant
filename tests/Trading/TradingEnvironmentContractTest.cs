using System.Text.Json;
using MarketAssistant.Applications.Cache;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 交易环境的对外契约（特征化测试）：持久化分区键、缓存键、设置文件表示、默认环境语义。
/// 这些字符串与数值已经落盘或进入缓存，重构交易场所维度时必须保持不变。
/// </summary>
[TestClass]
public sealed class TradingEnvironmentContractTest
{
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveSpot, "crypto-live-spot", "CryptoAccountSummary_Binance_LiveSpot")]
    [DataRow(TradingMode.LiveFutures, "crypto-live-futures", "CryptoAccountSummary_Binance_LiveFutures")]
    [DataRow(TradingMode.FuturesTestnet, "crypto-binance-futures-testnet", "CryptoAccountSummary_Binance_FuturesTestnet")]
    [DataRow(TradingMode.SpotDemo, "crypto-binance-spot-demo", "CryptoAccountSummary_Binance_SpotDemo")]
    public void EnvironmentAndCacheKeys_ShouldKeepPersistedStrings(
        TradingMode mode, string environmentKey, string cacheKey)
    {
        var environment = new TradingEnvironment(TradingVenue.Binance, mode);

        Assert.AreEqual(environmentKey, TradingEnvironmentKeys.From(environment), "币安四个环境键已落盘，不得改名");
        Assert.AreEqual(cacheKey, CacheKeys.GetCryptoAccountSummaryKey(environment));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CacheKey_ShouldDifferPerVenue_SoATwoSecondStaleReadCannotCrossExchanges()
    {
        // 币安与 OKX 的合约实盘都是 LiveFutures：只按模式分键会让两家共用缓存项，
        // 切到 OKX 后的缓存有效期内会读到币安的余额，还被标成 OKX 的名字。
        var binance = CacheKeys.GetCryptoAccountSummaryKey(
            new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveFutures));
        var okx = CacheKeys.GetCryptoAccountSummaryKey(
            new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures));

        Assert.AreNotEqual(binance, okx, "同一模式在两家交易所是不同账户，缓存键必须不同");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveSpot, 0)]
    [DataRow(TradingMode.LiveFutures, 2)]
    [DataRow(TradingMode.FuturesTestnet, 3)]
    [DataRow(TradingMode.SpotDemo, 4)]
    public void TradingModeNumericValues_ShouldStayFrozen(TradingMode mode, int persistedValue)
    {
        Assert.AreEqual(persistedValue, (int)mode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void TradingVenueNumericValues_ShouldStayFrozen()
    {
        // 场所数值随凭证与环境分区键持久化，不得调整。
        // 用序列化值断言，避免对常量直接比较被分析器判定为恒真。
        StringAssert.Contains(
            JsonSerializer.Serialize(new { Venue = TradingVenue.Binance }), "0");
        StringAssert.Contains(
            JsonSerializer.Serialize(new { Venue = TradingVenue.Okx }), "1");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UnsupportedCombination_ShouldThrowInsteadOfFallingBackToADefaultPartition()
    {
        // OKX 只做合约：现货组合必须明确失败，绝不能静默落进币安现货分区。
        // 此前 FromMode 的 `_ => LiveSpot` 正是这类静默错误。
        Assert.ThrowsExactly<InvalidOperationException>(
            () => TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveSpot)));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Okx, TradingMode.SpotDemo)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OkxFutures_ShouldHaveItsOwnPartitionKeyDistinctFromBinance()
    {
        var binance = TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveFutures));
        var okx = TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures));

        Assert.AreNotEqual(binance, okx, "同一个 LiveFutures 在两家交易所是不同账户，分区键必须不同");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void HyperliquidMainnetAndTestnet_ShouldHaveTheirOwnPartitionKeys()
    {
        var mainnet = TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures));
        var testnet = TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet));

        Assert.AreEqual("crypto-hyperliquid-live-futures", mainnet, "新键一经落盘不得改名");
        Assert.AreEqual("crypto-hyperliquid-futures-testnet", testnet, "新键一经落盘不得改名");
        Assert.AreNotEqual(mainnet, testnet, "主网与测试网是两个账户，策略 / 持仓 / 交易记录与凭证必须分区");
        var others = new[]
        {
            TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveFutures)),
            TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures)),
            TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Binance, TradingMode.FuturesTestnet)),
            TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Okx, TradingMode.FuturesTestnet)),
        };
        CollectionAssert.DoesNotContain(others, mainnet, "同为「合约实盘」，三家交易所的策略 / 持仓 / 交易记录不能混在一个分区");
        CollectionAssert.DoesNotContain(others, testnet, "同为「合约测试网」，三家交易所的策略 / 持仓 / 交易记录不能混在一个分区");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveSpot, DisplayName = "Hyperliquid 只做永续：现货必须明确失败，不能落进别的分区")]
    [DataRow(TradingMode.SpotDemo)]
    public void HyperliquidSpotCombinations_ShouldThrowInsteadOfFallingBackToADefaultPartition(TradingMode mode)
    {
        Assert.ThrowsExactly<InvalidOperationException>(
            () => TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Hyperliquid, mode)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SupportedModes_ShouldFollowVenueCapability()
    {
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Binance, TradingMode.LiveSpot));
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Binance, TradingMode.SpotDemo));
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Okx, TradingMode.LiveFutures));
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Okx, TradingMode.FuturesTestnet));
        Assert.IsFalse(
            TradingEnvironmentKeys.IsSupported(TradingVenue.Okx, TradingMode.LiveSpot),
            "OKX 目前只做合约（docs/trading.md 第九节）");
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Hyperliquid, TradingMode.LiveFutures));
        Assert.IsTrue(TradingEnvironmentKeys.IsSupported(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet));
        Assert.IsFalse(
            TradingEnvironmentKeys.IsSupported(TradingVenue.Hyperliquid, TradingMode.LiveSpot),
            "Hyperliquid 只做永续");
        CollectionAssert.AreEqual(
            new[] { TradingMode.LiveFutures, TradingMode.FuturesTestnet },
            TradingEnvironmentService.SupportedModesOf(TradingVenue.Hyperliquid).ToArray(),
            "与币安 / OKX 一样：一个实盘、一个模拟");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveFutures)]
    [DataRow(TradingMode.FuturesTestnet)]
    public void ApplyDefaultEnvironment_Hyperliquid_ShouldSwitchAndPersistWithoutAnyFeatureFlag(TradingMode mode)
    {
        var context = TradingTestEnvironment.Create(TradingMode.LiveFutures);
        var hyperliquid = new TradingEnvironment(TradingVenue.Hyperliquid, mode);

        context.Environment.ApplyDefaultEnvironment(hyperliquid);

        Assert.AreEqual(hyperliquid, context.Environment.DefaultEnvironment);
        Assert.AreEqual(TradingVenue.Hyperliquid, context.Setting.CryptoTradingVenue);
        Assert.AreEqual(mode, context.Setting.CryptoTradingMode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UserSettingJson_WithTheRemovedHyperliquidFlag_ShouldStillLoad()
    {
        // 「Hyperliquid 测试网交易」开关已删除；开发期间保存过它的设置文件必须照常读回，该字段被忽略
        var restored = JsonSerializer.Deserialize<UserSetting>(
            """{"CryptoTradingVenue":2,"CryptoTradingMode":2,"EnableHyperliquidTrading":true}""");

        Assert.AreEqual(TradingVenue.Hyperliquid, restored!.CryptoTradingVenue);
        Assert.AreEqual(TradingMode.LiveFutures, restored.CryptoTradingMode);
        Assert.DoesNotContain("EnableHyperliquidTrading", JsonSerializer.Serialize(restored), "删掉的开关不应再被写回设置文件");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void HyperliquidLabels_ShouldDistinguishMainnetFromTestnet()
    {
        var mainnet = new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures);
        var testnet = new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet);

        Assert.AreEqual("Hyperliquid 实盘永续", TradingEnvironmentService.GetDisplayName(mainnet));
        Assert.AreEqual("Hyperliquid 测试网永续", TradingEnvironmentService.GetDisplayName(testnet));
        Assert.IsFalse(mainnet.IsTestnet, "主网是真实资金，计入净值，启动与创建策略时需要实盘二次确认");
        Assert.IsTrue(testnet.IsTestnet);
        StringAssert.Contains(TradingEnvironmentService.GetDescription(mainnet), "主网");
        StringAssert.Contains(TradingEnvironmentService.GetDescription(mainnet), "1:1");
        StringAssert.Contains(TradingEnvironmentService.GetDescription(testnet), "测试网");
        StringAssert.Contains(TradingEnvironmentService.GetDescription(testnet), "1:1");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UserSettingJson_ShouldStoreTradingModeAsNumberUnderLegacyPropertyName()
    {
        var restored = JsonSerializer.Deserialize<UserSetting>("""{"CryptoTradingMode":3}""");
        Assert.AreEqual(TradingMode.FuturesTestnet, restored!.CryptoTradingMode);

        var json = JsonSerializer.Serialize(new UserSetting { CryptoTradingMode = TradingMode.LiveFutures });
        StringAssert.Contains(json, "\"CryptoTradingMode\":2");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UserSettingJson_WithoutTradingMode_ShouldDefaultToLiveSpot()
    {
        var restored = JsonSerializer.Deserialize<UserSetting>("{}");
        Assert.AreEqual(TradingMode.LiveSpot, restored!.CryptoTradingMode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UserSettingJson_WithoutVenue_ShouldDefaultToBinance()
    {
        // 老用户没有 CryptoTradingVenue 字段，升级后必须仍是币安（行为与升级前一致）
        var restored = JsonSerializer.Deserialize<UserSetting>("""{"CryptoTradingMode":2}""");
        Assert.AreEqual(TradingVenue.Binance, restored!.CryptoTradingVenue);

        var json = JsonSerializer.Serialize(new UserSetting { CryptoTradingVenue = TradingVenue.Okx });
        StringAssert.Contains(json, "\"CryptoTradingVenue\":1");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingMode.LiveSpot, false, "Binance 实盘现货")]
    [DataRow(TradingMode.LiveFutures, false, "Binance 实盘合约")]
    [DataRow(TradingMode.FuturesTestnet, true, "Binance Futures Testnet")]
    [DataRow(TradingMode.SpotDemo, true, "Binance 现货 Demo")]
    public void ModeLabels_ShouldKeepBinanceDisplayContract(TradingMode mode, bool isTestnet, string displayName)
    {
        var environment = new TradingEnvironment(TradingVenue.Binance, mode);

        Assert.AreEqual(displayName, TradingEnvironmentService.GetDisplayName(environment));
        Assert.AreEqual(isTestnet, environment.IsTestnet);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OkxLabels_ShouldSayOkxAndDistinguishSimulatedFromLive()
    {
        Assert.AreEqual(
            "OKX 实盘合约",
            TradingEnvironmentService.GetDisplayName(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures)));
        Assert.AreEqual(
            "OKX 模拟合约",
            TradingEnvironmentService.GetDisplayName(new TradingEnvironment(TradingVenue.Okx, TradingMode.FuturesTestnet)));
        Assert.IsTrue(new TradingEnvironment(TradingVenue.Okx, TradingMode.FuturesTestnet).IsTestnet);
        Assert.IsFalse(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveFutures).IsTestnet);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ApplyDefaultEnvironment_ShouldPersistAndNotifyOnce()
    {
        var context = TradingTestEnvironment.Create(TradingMode.SpotDemo);
        var notified = new List<TradingEnvironment>();
        context.Environment.DefaultEnvironmentChanged += notified.Add;
        var target = new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveFutures);

        context.Environment.ApplyDefaultEnvironment(target);

        Assert.AreEqual(target, context.Environment.DefaultEnvironment);
        Assert.AreEqual(TradingMode.LiveFutures, context.Setting.CryptoTradingMode, "设为默认必须持久化，重启后保持一致");
        Assert.AreEqual(TradingVenue.Binance, context.Setting.CryptoTradingVenue);
        CollectionAssert.AreEqual(new[] { target }, notified);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(TradingVenue.Okx, TradingMode.LiveSpot)]
    [DataRow(TradingVenue.Hyperliquid, TradingMode.LiveSpot)]
    [DataRow(TradingVenue.Hyperliquid, TradingMode.SpotDemo)]
    public void ApplyDefaultEnvironment_UnsupportedCombination_ShouldBeRejected(TradingVenue venue, TradingMode mode)
    {
        var context = TradingTestEnvironment.Create(TradingMode.LiveFutures);

        Assert.ThrowsExactly<FriendlyException>(
            () => context.Environment.ApplyDefaultEnvironment(new TradingEnvironment(venue, mode)));

        Assert.AreEqual(
            new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveFutures),
            context.Environment.DefaultEnvironment,
            "不支持的组合必须被拒绝，默认环境保持不变");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ApplyDefaultEnvironment_SameEnvironment_ShouldNotPersistOrNotify()
    {
        var context = TradingTestEnvironment.Create(TradingMode.SpotDemo);
        var notified = false;
        context.Environment.DefaultEnvironmentChanged += _ => notified = true;

        context.Environment.ApplyDefaultEnvironment(
            new TradingEnvironment(TradingVenue.Binance, TradingMode.SpotDemo));

        Assert.IsFalse(notified);
        context.Settings.Verify(s => s.UpdateSetting(It.IsAny<Action<UserSetting>>()), Times.Never);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DefaultEnvironment_ShouldStartFromThePersistedSetting()
    {
        var context = TradingTestEnvironment.Create(TradingMode.FuturesTestnet, TradingVenue.Hyperliquid);

        Assert.AreEqual(
            new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.FuturesTestnet),
            context.Environment.DefaultEnvironment);
    }
}