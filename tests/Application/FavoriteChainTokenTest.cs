using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 链上代币自选：键 <c>chain:address</c> 的大小写有意义（Solana base58 区分大小写），
/// 每次启动都会跑一遍归一化迁移，必须保证它不会把这类键大写、也不会按大写去重。
/// 全部使用临时数据库，不碰开发者本机的 market.db。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class FavoriteChainTokenTest
{
    private const string PepeAddress = "0x6982508145454ce325ddbe47a25d4ec3d2311933";
    private const string BonkMint = "DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263";

    private TemporaryDirectory _directory = null!;
    private string _dbPath = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = new TemporaryDirectory();
        _dbPath = Path.Combine(_directory.Path, "market.db");
    }

    [TestCleanup]
    public void Cleanup()
    {
        _directory.Dispose();
    }

    /// <summary>每次调用都得到一个全新的服务实例，相当于应用重启后重新执行初始化迁移。</summary>
    private FavoriteService CreateService(MarketType marketType = MarketType.Crypto)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton(marketType, new Mock<IAssetInfoService>().Object);
        return new FavoriteService(marketType, services.BuildServiceProvider(), NullLogger<FavoriteService>.Instance, _dbPath);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> CodesAsync(FavoriteService service) =>
        [.. (await service.GetFavoritesCodesAsync()).Select(favorite => favorite.Code)];

    [TestMethod]
    public async Task ChainTokenFavorites_SurviveRestartWithExactKeys()
    {
        var first = CreateService();
        await first.AddFavoriteAsync("Ethereum:0x6982508145454Ce325dDbE47a25d4ec3d2311933", "Ethereum");
        await first.AddFavoriteAsync($"solana:{BonkMint}", "Solana");
        await first.AddFavoriteAsync("btcusdt", "Binance");

        var restarted = CreateService();

        CollectionAssert.AreEquivalent(
            new[] { $"ethereum:{PepeAddress}", $"solana:{BonkMint}", "BTCUSDT" },
            await CodesAsync(restarted));
    }

    [TestMethod]
    public async Task LegacyExchangeRows_AreStillNormalizedAlongsideChainTokens()
    {
        var first = CreateService();
        await first.AddFavoriteAsync($"solana:{BonkMint}", "Solana");
        await ExecuteAsync("""
            INSERT INTO favorite_assets (code, market, market_type, created_at) VALUES ('btc', 'Binance', 1, '2026-01-01T00:00:00Z');
            INSERT INTO favorite_assets (code, market, market_type, created_at) VALUES ('ethusdt', 'Binance', 1, '2026-01-02T00:00:00Z');
            """);

        var restarted = CreateService();

        CollectionAssert.AreEquivalent(
            new[] { $"solana:{BonkMint}", "BTCUSDT", "ETHUSDT" },
            await CodesAsync(restarted));
    }

    [TestMethod]
    public async Task SolanaMintsDifferingOnlyByCase_AreDistinctAndSurviveRestart()
    {
        var first = CreateService();
        await first.AddFavoriteAsync($"solana:{BonkMint}", "Solana");
        await first.AddFavoriteAsync($"solana:{BonkMint.ToLowerInvariant()}", "Solana");

        var restarted = CreateService();

        CollectionAssert.AreEquivalent(
            new[] { $"solana:{BonkMint}", $"solana:{BonkMint.ToLowerInvariant()}" },
            await CodesAsync(restarted));
    }

    [TestMethod]
    public async Task IsFavoriteAndRemove_AcceptChecksumCaseEvmAddress()
    {
        var service = CreateService();
        await service.AddFavoriteAsync($"ethereum:{PepeAddress}", "Ethereum");
        const string checksumCase = "Ethereum:0x6982508145454Ce325dDbE47a25d4ec3d2311933";

        Assert.IsTrue(await service.IsFavoriteAsync(checksumCase, "Ethereum"));

        await service.RemoveFavoriteAsync(checksumCase, "Ethereum");

        Assert.IsFalse(await service.IsFavoriteAsync($"ethereum:{PepeAddress}", "Ethereum"));
    }

    [TestMethod]
    public async Task IsFavorite_SolanaMint_IsCaseSensitive()
    {
        var service = CreateService();
        await service.AddFavoriteAsync($"solana:{BonkMint}", "Solana");

        Assert.IsTrue(await service.IsFavoriteAsync($"solana:{BonkMint}", "Solana"));
        Assert.IsFalse(await service.IsFavoriteAsync($"solana:{BonkMint.ToLowerInvariant()}", "Solana"));
    }

    [TestMethod]
    public async Task AddFavorite_UnsupportedChain_ThrowsFriendlyException()
    {
        var service = CreateService();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => service.AddFavoriteAsync($"pulsechain:{PepeAddress}", "PulseChain"));
    }

    [TestMethod]
    public async Task ExistingExchangeFavorites_ReadAndRemoveUnchanged()
    {
        var service = CreateService();
        await service.AddFavoriteAsync("btc", "Binance");

        Assert.IsTrue(await service.IsFavoriteAsync("BTCUSDT", "Binance"));

        await service.RemoveFavoriteAsync("btcusdt", "Binance");

        Assert.IsFalse(await service.IsFavoriteAsync("BTCUSDT", "Binance"));
    }
}
