using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Dialog;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static TestMarketAssistant.Application.PortfolioWorld;

namespace TestMarketAssistant.Application;

/// <summary>
/// 监控地址二级页：录入校验就地提示、重复地址提示、删除前确认，以及添加 / 删除后列表原地增减。
/// 列表直接读本地记录，不经估值快照。
/// </summary>
[TestClass]
public sealed class WatchAddressPageViewModelTest
{
    private PortfolioWorld _world = null!;
    private Mock<IDialogService> _dialogs = null!;

    [TestInitialize]
    public void Setup()
    {
        _world = new PortfolioWorld();
        _dialogs = new Mock<IDialogService>();
        SetupConfirmation(accepted: true);
    }

    [TestCleanup]
    public void Cleanup() => _world.Dispose();

    private void SetupConfirmation(bool accepted) =>
        _dialogs
            .Setup(dialogs => dialogs.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(accepted);

    /// <summary>构造时页面会自行发起首次加载；等它落定后再断言。</summary>
    private async Task<WatchAddressPageViewModel> CreateAsync()
    {
        var viewModel = new WatchAddressPageViewModel(
            _world.Service,
            _world.Store,
            _dialogs.Object,
            NullLogger<WatchAddressPageViewModel>.Instance);
        Assert.IsTrue(
            await TestWait.WaitUntilAsync(() => viewModel.State is not (LoadState.Idle or LoadState.Loading), TimeSpan.FromSeconds(10)),
            "页面首次加载没有落定");

        return viewModel;
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithExistingAddress_ShouldListIt()
    {
        await _world.Store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", EvmHolder), "冷钱包");

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State);
        Assert.IsTrue(viewModel.ShowContent);
        Assert.IsTrue(viewModel.HasAddresses);
        var row = viewModel.Addresses.Single();
        Assert.AreEqual("Ethereum", row.ChainName);
        Assert.Contains("冷钱包", row.Name);
        Assert.AreEqual(EvmHolder, row.AddressText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AddWatchAddress_WithValidAddress_ShouldListItAndClearTheForm()
    {
        var viewModel = await CreateAsync();
        viewModel.SelectedChain = viewModel.ChainOptions.Single(option => option.Chain == "ethereum");
        viewModel.WatchAddress = EvmHolder;
        viewModel.WatchLabel = "冷钱包";

        await viewModel.AddWatchAddressCommand.ExecuteAsync(null);

        Assert.AreEqual(string.Empty, viewModel.WatchError);
        Assert.AreEqual(string.Empty, viewModel.WatchAddress);
        Assert.AreEqual(string.Empty, viewModel.WatchLabel);
        var row = viewModel.Addresses.Single();
        Assert.Contains("冷钱包", row.Name);
        Assert.HasCount(1, await _world.Store.GetWatchAddressesAsync());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AddWatchAddress_WithInvalidAddress_ShouldShowServiceMessage()
    {
        var viewModel = await CreateAsync();
        viewModel.SelectedChain = viewModel.ChainOptions.Single(option => option.Chain == "ethereum");
        viewModel.WatchAddress = "0x123";

        await viewModel.AddWatchAddressCommand.ExecuteAsync(null);

        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.WatchError));
        Assert.AreEqual("0x123", viewModel.WatchAddress, "校验失败时保留已填内容");
        Assert.IsEmpty(viewModel.Addresses);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AddWatchAddress_WhenDuplicate_ShouldShowInlineError()
    {
        var viewModel = await CreateAsync();
        viewModel.SelectedChain = viewModel.ChainOptions.Single(option => option.Chain == "ethereum");
        viewModel.WatchAddress = EvmHolder;
        await viewModel.AddWatchAddressCommand.ExecuteAsync(null);

        viewModel.WatchAddress = EvmHolder;
        await viewModel.AddWatchAddressCommand.ExecuteAsync(null);

        Assert.Contains("已在监控列表", viewModel.WatchError);
        Assert.HasCount(1, viewModel.Addresses, "重复地址不会再加一行");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RemoveWatchAddress_WhenConfirmed_ShouldDeleteRecordAndDropTheRow()
    {
        await _world.Store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", EvmHolder), "冷钱包");
        var viewModel = await CreateAsync();

        await viewModel.RemoveWatchAddressCommand.ExecuteAsync(viewModel.Addresses.Single());

        _dialogs.Verify(dialogs => dialogs.ShowConfirmationAsync(
            "删除监控地址", It.Is<string>(message => message.Contains("冷钱包")), "删除", "取消",
            It.IsAny<CancellationToken>(), It.IsAny<bool>(), true), Times.Once, "删除前必须弹出危险确认");
        Assert.IsEmpty(viewModel.Addresses);
        Assert.IsFalse(viewModel.HasAddresses);
        Assert.IsEmpty(await _world.Store.GetWatchAddressesAsync());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RemoveWatchAddress_WhenDeclined_ShouldKeepTheRecord()
    {
        await _world.Store.AddWatchAddressAsync(WalletAddress.Parse("ethereum", EvmHolder), "冷钱包");
        var viewModel = await CreateAsync();
        SetupConfirmation(accepted: false);

        await viewModel.RemoveWatchAddressCommand.ExecuteAsync(viewModel.Addresses.Single());

        Assert.HasCount(1, viewModel.Addresses);
        Assert.HasCount(1, await _world.Store.GetWatchAddressesAsync());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task WatchAddressForm_ShouldOfferChainsIncludingBitcoin()
    {
        var viewModel = await CreateAsync();

        Assert.IsNotEmpty(viewModel.ChainOptions);
        Assert.Contains(option => option.Chain == WalletAddress.BitcoinChain, viewModel.ChainOptions, "监控地址的链包含比特币");
        Assert.AreEqual(viewModel.ChainOptions[0], viewModel.SelectedChain);
    }
}
