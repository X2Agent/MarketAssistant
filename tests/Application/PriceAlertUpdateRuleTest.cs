using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 规则原地更新：保留 Id 与 CreatedAt、配置落库后重启可见；不存在的规则更新为无操作。
/// 数据库用临时文件，行情链路不会被触发（不喂价）。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PriceAlertUpdateRuleTest
{
    private TemporaryDirectory _directory = null!;
    private string _dbPath = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = new TemporaryDirectory();
        _dbPath = Path.Combine(_directory.Path, "market.db");
    }

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    [TestMethod]
    public async Task UpdateRule_ShouldKeepIdentityAndPersistNewConfiguration()
    {
        var createdAt = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var service = CreateService();
        try
        {
            await service.InitializeAsync();
            await service.AddRuleAsync(new PriceAlertRule
            {
                Id = "rule-1",
                AssetCode = "BTCUSDT",
                AssetName = "BTC",
                MarketType = MarketType.Crypto,
                Condition = AlertCondition.PriceAbove,
                TargetPrice = 100m,
                CreatedAt = createdAt,
                Enabled = true
            });

            await service.UpdateRuleAsync(new PriceAlertRule
            {
                Id = "rule-1",
                AssetCode = "BTCUSDT",
                AssetName = "BTC",
                MarketType = MarketType.Crypto,
                Condition = AlertCondition.PriceBelow,
                TargetPrice = 80m,
                CooldownMinutes = 30
            });

            var rule = service.Rules.Single();
            Assert.AreEqual("rule-1", rule.Id);
            Assert.AreEqual(createdAt, rule.CreatedAt);
            Assert.AreEqual(AlertCondition.PriceBelow, rule.Condition);
            Assert.AreEqual(80m, rule.TargetPrice);
            Assert.AreEqual(30, rule.CooldownMinutes);
            Assert.IsTrue(rule.Enabled, "更新不得改动启停状态");
        }
        finally
        {
            await service.DisposeAsync();
        }

        // 同一数据库新建实例，相当于应用重启：新配置必须已落库
        var restarted = CreateService();
        try
        {
            await restarted.InitializeAsync();
            var rule = restarted.Rules.Single();
            Assert.AreEqual(AlertCondition.PriceBelow, rule.Condition);
            Assert.AreEqual(80m, rule.TargetPrice);
            Assert.AreEqual(createdAt, rule.CreatedAt);
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task UpdateRule_UnknownId_ShouldBeNoOp()
    {
        var service = CreateService();
        try
        {
            await service.InitializeAsync();
            await service.UpdateRuleAsync(new PriceAlertRule
            {
                Id = "missing",
                AssetCode = "BTCUSDT",
                AssetName = "BTC",
                MarketType = MarketType.Crypto,
                Condition = AlertCondition.PriceAbove,
                TargetPrice = 100m
            });

            Assert.AreEqual(0, service.Rules.Count);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    private PriceAlertService CreateService()
    {
        var favorites = new Mock<IFavoriteService>();
        favorites.Setup(service => service.GetFavoritesCodesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<FavoriteAsset>());
        var services = new ServiceCollection();
        services.AddKeyedSingleton(MarketType.Crypto, favorites.Object);
        services.AddKeyedSingleton(MarketType.AShare, favorites.Object);

        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());

        var httpFactory = Mock.Of<IHttpClientFactory>();
        var chainTokens = new ChainTokenMarketService(
            new DexScreenerClient(httpFactory, NullLogger<DexScreenerClient>.Instance),
            new GeckoTerminalClient(httpFactory, NullLogger<GeckoTerminalClient>.Instance),
            new MemoryCache(new MemoryCacheOptions()));

        return new PriceAlertService(
            new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance),
            Mock.Of<IAlertCenterService>(),
            settings.Object,
            new ClsQuoteClient(httpFactory),
            chainTokens,
            new AlertRuleSymbolResolver(services.BuildServiceProvider(), NullLogger<AlertRuleSymbolResolver>.Instance),
            NullLogger<PriceAlertService>.Instance,
            _dbPath,
            chainTokenPollingInterval: TimeSpan.FromHours(1));
    }
}
