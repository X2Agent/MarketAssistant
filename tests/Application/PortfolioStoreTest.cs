using MarketAssistant.Applications.Portfolio;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>资产总览本地存储：监控地址的读写、重启后保留、重复地址拒绝。临时数据库，不碰本机 market.db。</summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PortfolioStoreTest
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
    public void Cleanup()
    {
        _directory.Dispose();
    }

    /// <summary>每次调用得到全新的实例，相当于应用重启。</summary>
    private PortfolioStore CreateStore() => new(NullLogger<PortfolioStore>.Instance, _dbPath);

    [TestMethod]
    public async Task WatchAddresses_AddListRemove_SurviveRestart()
    {
        var ethereum = WalletAddress.Parse("ethereum", "0x1111111111111111111111111111111111111111");
        var solana = WalletAddress.Parse("solana", "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM");
        var store = CreateStore();

        var first = await store.AddWatchAddressAsync(ethereum, "冷钱包");
        var second = await store.AddWatchAddressAsync(solana, null);

        var restarted = await CreateStore().GetWatchAddressesAsync();
        Assert.HasCount(2, restarted);
        Assert.AreEqual(first, restarted[0]);
        Assert.AreEqual("冷钱包", restarted[0].Label);
        Assert.AreEqual(solana, restarted[1].Address);
        Assert.IsNull(restarted[1].Label);

        await store.RemoveWatchAddressAsync(first.Id);
        var afterRemove = await CreateStore().GetWatchAddressesAsync();
        Assert.AreEqual(second.Id, afterRemove.Single().Id);
    }

    [TestMethod]
    public async Task AddWatchAddress_SameAddressOnSameChain_IsRejectedButOtherChainIsAllowed()
    {
        var store = CreateStore();
        await store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", "0x1111111111111111111111111111111111111111"), null);

        var duplicate = await Assert.ThrowsExactlyAsync<FriendlyException>(() =>
            store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", "0x1111111111111111111111111111111111111111"), "另一个标签"));
        await store.AddWatchAddressAsync(WalletAddress.Parse("bsc", "0x1111111111111111111111111111111111111111"), null);

        Assert.Contains("已在监控列表", duplicate.Message);
        Assert.HasCount(2, await store.GetWatchAddressesAsync());
    }
}
