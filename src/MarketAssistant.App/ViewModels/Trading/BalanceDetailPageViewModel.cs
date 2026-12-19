using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 带占比的余额显示项，用于余额详情页表格展示。
/// </summary>
public sealed class BalanceDisplayItem
{
    public string Asset { get; init; } = string.Empty;
    public decimal Free { get; init; }
    public decimal Locked { get; init; }
    public decimal ValueUSDT { get; init; }
    public decimal PortfolioPercent { get; init; }
}

/// <summary>
/// 某个交易环境的账户余额详情。环境由导航参数传入（交易监控的「余额详情」入口带上自己的环境），缺省取默认环境。
/// </summary>
public partial class BalanceDetailPageViewModel : ViewModelBase, INavigationAware
{
    private readonly TradingRuntimes _runtimes;
    private readonly TradingEnvironmentService _environmentService;
    private TradingEnvironment _environment;

    public BalanceDetailPageViewModel(
        TradingRuntimes runtimes,
        TradingEnvironmentService environmentService,
        ILogger<BalanceDetailPageViewModel> logger)
        : base(logger)
    {
        _runtimes = runtimes;
        _environmentService = environmentService;
        _environment = environmentService.DefaultEnvironment;
        EmptyMessage = "暂无余额数据";
        SetRetryCommand(() => RefreshAsync());
    }

    public ObservableCollection<BalanceDisplayItem> Balances { get; } = [];

    [ObservableProperty] private decimal _totalValueUSDT;
    [ObservableProperty] private decimal _availableUSDT;
    [ObservableProperty] private decimal _lockedValueUSDT;
    [ObservableProperty] private decimal _positionValueUSDT;
    [ObservableProperty] private decimal _positionPercent;
    [ObservableProperty] private bool _hasData;

    /// <summary>本页展示的交易环境名称。</summary>
    [ObservableProperty] private string _environmentText = string.Empty;

    public override string Title => "账户余额";

    public void OnNavigatedTo(object? parameter, bool isReactivation)
    {
        if (isReactivation)
            return;

        _environment = parameter is TradingEnvironment environment ? environment : _environmentService.DefaultEnvironment;
        EnvironmentText = TradingEnvironmentService.GetDisplayName(_environment);
        _ = RefreshAsync();
    }

    public void OnNavigatedFrom() { }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync(async ct =>
        {
            var summary = await _runtimes.GetRuntime(_environment).Portfolio.GetAccountBalanceSummaryAsync(ct);

            TotalValueUSDT = summary.TotalValueUSDT;
            AvailableUSDT = CryptoPortfolioService.GetUsdtBalance(summary);

            Balances.Clear();
            decimal lockedTotal = 0;
            foreach (var asset in summary.Assets)
            {
                var unitPrice = GetAssetUnitPrice(asset);
                lockedTotal += asset.Locked * unitPrice;

                Balances.Add(new BalanceDisplayItem
                {
                    Asset = asset.Asset,
                    Free = asset.Free,
                    Locked = asset.Locked,
                    ValueUSDT = asset.ValueUSDT,
                    PortfolioPercent = TotalValueUSDT > 0 ? asset.ValueUSDT / TotalValueUSDT * 100 : 0
                });
            }

            LockedValueUSDT = lockedTotal;
            PositionValueUSDT = TotalValueUSDT - AvailableUSDT;
            PositionPercent = TotalValueUSDT > 0 ? PositionValueUSDT / TotalValueUSDT * 100 : 0;
            HasData = Balances.Count > 0;
            return HasData;
        }, "加载账户余额");
    }

    /// <summary>
    /// 获取单个资产的 USDT 折算单价（ValueUSDT / (Free + Locked)）。
    /// </summary>
    private static decimal GetAssetUnitPrice(AssetBalance asset)
    {
        var total = asset.Free + asset.Locked;
        return total > 0 ? asset.ValueUSDT / total : 0;
    }
}
