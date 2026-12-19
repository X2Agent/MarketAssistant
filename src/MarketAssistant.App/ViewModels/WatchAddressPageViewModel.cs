using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Dialog;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 二级页面「监控地址」：添加与删除只读监控地址，与「交易所接入」同构，不属于任何页签。
/// 列表直接读本地记录，不经估值快照；返回资产总览时由交易台重新读取快照。
/// 录入校验在 <see cref="PortfolioService"/> 里只做一次。
/// </summary>
public partial class WatchAddressPageViewModel : ViewModelBase
{
    private readonly PortfolioService _portfolioService;
    private readonly PortfolioStore _portfolioStore;
    private readonly IDialogService _dialogService;

    public override string Title => "监控地址";

    public ObservableCollection<WatchAddressRow> Addresses { get; } = [];

    public IReadOnlyList<ChainOption> ChainOptions { get; } =
    [
        .. WalletAddress.SupportedChains.Select(chain => new ChainOption(chain, WalletAddress.ToChainDisplayName(chain)))
    ];

    [ObservableProperty]
    private ChainOption _selectedChain;

    [ObservableProperty]
    private string _watchAddress = string.Empty;

    [ObservableProperty]
    private string _watchLabel = string.Empty;

    /// <summary>监控地址表单的校验错误；空串表示没有错误。</summary>
    [ObservableProperty]
    private string _watchError = string.Empty;

    [ObservableProperty]
    private bool _hasAddresses;

    public WatchAddressPageViewModel(
        PortfolioService portfolioService,
        PortfolioStore portfolioStore,
        IDialogService dialogService,
        ILogger<WatchAddressPageViewModel> logger)
        : base(logger)
    {
        _portfolioService = portfolioService;
        _portfolioStore = portfolioStore;
        _dialogService = dialogService;
        _selectedChain = ChainOptions[0];

        SetRetryCommand(LoadAddressesAsync);
        _ = LoadAddressesAsync();
    }

    /// <summary>读取已监控地址列表。没有记录也算加载成功，添加表单始终可见；只有读取本身抛错才是失败态。</summary>
    [RelayCommand]
    private Task LoadAddressesAsync() => LoadAsync(async cancellationToken =>
    {
        Replace(Addresses, (await _portfolioStore.GetWatchAddressesAsync(cancellationToken)).Select(entry => new WatchAddressRow(entry)));
        HasAddresses = Addresses.Count > 0;
        return true;
    }, "加载监控地址");

    private async Task ReloadAddressesAsync()
    {
        Replace(Addresses, (await _portfolioStore.GetWatchAddressesAsync()).Select(entry => new WatchAddressRow(entry)));
        HasAddresses = Addresses.Count > 0;
    }

    /// <summary>添加监控地址：链与地址格式由服务校验，重复地址同样作为表单错误提示。</summary>
    [RelayCommand]
    private Task AddWatchAddressAsync() => SafeExecuteAsync(async () =>
    {
        WatchError = string.Empty;
        try
        {
            await _portfolioService.AddWatchAddressAsync(SelectedChain.Chain, WatchAddress, WatchLabel);
        }
        catch (FriendlyException ex)
        {
            WatchError = ex.Message;
            return;
        }

        WatchAddress = WatchLabel = string.Empty;
        await ReloadAddressesAsync();
    }, "添加监控地址");

    [RelayCommand]
    private Task RemoveWatchAddressAsync(WatchAddressRow row) => SafeExecuteAsync(async () =>
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
            "删除监控地址",
            $"确定不再监控“{row.Name}”吗？只删除这条本地记录，链上资产不受影响。",
            "删除",
            "取消",
            destructive: true);
        if (!confirmed)
            return;

        await _portfolioStore.RemoveWatchAddressAsync(row.Id);
        await ReloadAddressesAsync();
    }, "删除监控地址");
}
