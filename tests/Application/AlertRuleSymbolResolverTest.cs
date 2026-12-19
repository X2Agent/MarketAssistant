using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

/// <summary>
/// 告警规则符号解析：自选股批量规则只覆盖交易所标的，链上代币行情走独立的 DEX 轮询，须由单标的规则承载。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class AlertRuleSymbolResolverTest
{
    private static AlertRuleSymbolResolver CreateResolver(params string[] favoriteCodes)
    {
        var favorites = new Mock<IFavoriteService>();
        favorites.Setup(service => service.GetFavoritesCodesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(favoriteCodes.Select(code => new FavoriteAsset { Code = code }).ToList());
        var services = new ServiceCollection();
        services.AddKeyedSingleton(MarketType.Crypto, favorites.Object);
        return new AlertRuleSymbolResolver(services.BuildServiceProvider(), NullLogger<AlertRuleSymbolResolver>.Instance);
    }

    [TestMethod]
    public async Task WatchlistRule_ExpandsExchangeFavoritesOnly_ExcludingChainTokens()
    {
        using var resolver = CreateResolver("BTCUSDT", ChainTokenFixtures.PepeKey, "ETHUSDT");
        var rule = new PriceAlertRule { MarketType = MarketType.Crypto, Scope = AlertScope.Watchlist };

        var symbols = await resolver.ResolveSymbolsAsync(rule);

        CollectionAssert.AreEqual(new[] { "BTCUSDT", "ETHUSDT" }, symbols.ToArray());
    }

    [TestMethod]
    public async Task SingleAssetRule_KeepsChainTokenKeyUntouched()
    {
        using var resolver = CreateResolver();
        var rule = new PriceAlertRule
        {
            MarketType = MarketType.Crypto,
            Scope = AlertScope.Single,
            AssetCode = ChainTokenFixtures.PepeKey
        };

        var symbols = await resolver.ResolveSymbolsAsync(rule);

        CollectionAssert.AreEqual(new[] { ChainTokenFixtures.PepeKey }, symbols.ToArray());
    }
}
