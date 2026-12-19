using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 资产总览页签（交易台，两个市场共用）：把交易所只读、监控地址两类来源读成一个估值快照，
/// 按基准币种（人民币 / 美元）折算展示总额、品类占比、来源状态与持仓明细；持仓一律按美元计价，基准为人民币而汇率缺失时只显示美元合计。
/// 页面每次进入都会重新创建并读取一次快照。
/// </summary>
public partial class PortfolioPageViewModel : ViewModelBase
{
    private readonly PortfolioService _portfolioService;
    private readonly IUserSettingService _settingService;
    private PortfolioSnapshot? _snapshot;

    public ObservableCollection<SourceRow> Sources { get; } = [];

    public ObservableCollection<AllocationRow> Allocations { get; } = [];

    public ObservableCollection<HoldingRow> Holdings { get; } = [];

    public ObservableCollection<HoldingRow> UnvaluedHoldings { get; } = [];

    /// <summary>基准币种下的总额；基准为人民币而汇率缺失时为“—”。</summary>
    [ObservableProperty]
    private string _totalText = "—";

    [ObservableProperty]
    private string _summaryCaption = string.Empty;

    /// <summary>美元合计；只在汇率缺失而总额无法折算时有内容。</summary>
    [ObservableProperty]
    private string _subtotalText = string.Empty;

    /// <summary>折算所用汇率的说明；基准为美元（无需折算）时为空串。</summary>
    [ObservableProperty]
    private string _fxText = string.Empty;

    /// <summary>汇率获取失败且总额因此无法折算时的提示；空串表示没有问题。</summary>
    [ObservableProperty]
    private string _fxErrorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCnyBase), nameof(IsUsdBase))]
    private PortfolioCurrency _baseCurrency;

    [ObservableProperty]
    private bool _hasHoldings;

    [ObservableProperty]
    private bool _hasUnvaluedHoldings;

    [ObservableProperty]
    private bool _hasAllocations;

    /// <summary>没有任何持仓（已估值与未估值都没有）时给出引导：添加监控地址，或在实盘模式配置交易所密钥。</summary>
    [ObservableProperty]
    private bool _showEmptyGuide;

    public bool IsCnyBase => BaseCurrency == PortfolioCurrency.Cny;

    public bool IsUsdBase => BaseCurrency == PortfolioCurrency.Usd;

    public PortfolioPageViewModel(
        PortfolioService portfolioService,
        IUserSettingService settingService,
        ILogger<PortfolioPageViewModel> logger)
        : base(logger)
    {
        _portfolioService = portfolioService;
        _settingService = settingService;
        _baseCurrency = settingService.CurrentSetting.Portfolio.BaseCurrency;

        SetRetryCommand(RefreshAsync);
        _ = RefreshAsync();
    }

    /// <summary>读取一份新的估值快照。无论有没有持仓都算加载成功；只有读取本身抛错才是失败态。</summary>
    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(async cancellationToken =>
    {
        Apply(await _portfolioService.GetSnapshotAsync(cancellationToken));
        return true;
    }, "加载资产总览");

    /// <summary>切换基准币种：写入设置并用已有快照重新折算，不重新请求网络。</summary>
    [RelayCommand]
    private void SelectBaseCurrency(PortfolioCurrency currency)
    {
        if (currency == BaseCurrency)
            return;

        _settingService.UpdateSetting(setting => setting.Portfolio.BaseCurrency = currency);
        BaseCurrency = currency;
        if (_snapshot is not null)
            Apply(_snapshot with { BaseCurrency = currency });
    }

    /// <summary>
    /// 去接入交易所：跳交易台的「交易所接入」二级页面（场所 / 模式 / 凭证）。
    /// 交易所账户的余额是资产总览的来源之一，空态时用户需要一条能直接走到配置的路径。
    /// </summary>
    [RelayCommand]
    private void OpenExchangeConnection() =>
        WeakReferenceMessenger.Default.Send(new NavigationMessage("ExchangeConnection"));

    /// <summary>打开「监控地址」二级页面：添加与删除只读监控地址，A 股下页签栏隐藏时这是页内入口。</summary>
    [RelayCommand]
    private void OpenWatchAddresses() =>
        WeakReferenceMessenger.Default.Send(new NavigationMessage("WatchAddresses"));

    private void Apply(PortfolioSnapshot snapshot)
    {
        _snapshot = snapshot;
        var baseCurrency = snapshot.BaseCurrency;
        var total = snapshot.TotalInBase;
        var valued = snapshot.ValuedHoldings.OrderByDescending(holding => holding.Value).ToList();

        Replace(Holdings, valued.Select(holding => new HoldingRow(holding, snapshot, total)));
        Replace(UnvaluedHoldings, snapshot.UnvaluedHoldings.Select(holding => new HoldingRow(holding, snapshot, total)));
        Replace(Sources, snapshot.Sources.Select(source => new SourceRow(source, BuildSourceValueText(snapshot, source))));
        Replace(Allocations, BuildAllocations(snapshot, total));

        HasHoldings = Holdings.Count > 0;
        HasUnvaluedHoldings = UnvaluedHoldings.Count > 0;
        HasAllocations = Allocations.Count > 0;
        ShowEmptyGuide = !HasHoldings && !HasUnvaluedHoldings;

        TotalText = total is { } value ? PortfolioFormat.Money(value, baseCurrency) : "—";
        SubtotalText = total is null
            ? $"美元资产 {PortfolioFormat.Money(snapshot.TotalUsd, PortfolioCurrency.Usd)}"
            : string.Empty;
        SummaryCaption = $"已估值 {Holdings.Count} 项"
            + (HasUnvaluedHoldings ? $"，另有 {UnvaluedHoldings.Count} 项未估值（不计入总额）" : string.Empty)
            + $" · 更新于 {snapshot.CapturedAtUtc.ToLocalTime():HH:mm:ss}";

        var needsFx = baseCurrency == PortfolioCurrency.Cny && valued.Count > 0;
        FxText = needsFx && snapshot.UsdToCnyRate is { } rate
            ? $"折算汇率 1 USD = {PortfolioFormat.Rate(rate)} CNY（open.er-api.com 日更汇率，缓存 6 小时）"
            : string.Empty;
        FxErrorText = total is null && snapshot.FxError is { } error
            ? $"汇率获取失败（{error}）：暂时无法折算成人民币，只显示美元资产合计；稍后点击“刷新”重试。"
            : string.Empty;
    }

    /// <summary>某个来源已估值持仓折算后的合计；任一行因汇率缺失无法折算时整体留空，不给出残缺的数。</summary>
    private static string BuildSourceValueText(PortfolioSnapshot snapshot, PortfolioSourceStatus source)
    {
        var values = snapshot.ValuedHoldings
            .Where(holding => holding.SourceName == source.Name)
            .Select(snapshot.ValueInBase)
            .ToList();
        return values.Count == 0 || values.Contains(null)
            ? string.Empty
            : PortfolioFormat.Money(values.Sum(value => value!.Value), snapshot.BaseCurrency);
    }

    /// <summary>品类占比只在总额可合并（汇率齐备）且大于 0 时给出；此时每一行都能折算到基准币种。</summary>
    private static IEnumerable<AllocationRow> BuildAllocations(PortfolioSnapshot snapshot, decimal? total)
    {
        if (total is not > 0)
            return [];

        return snapshot.ValuedHoldings
            .GroupBy(holding => holding.Category)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var value = group.Sum(holding => snapshot.ValueInBase(holding)!.Value);
                return new AllocationRow(
                    PortfolioFormat.CategoryName(group.Key),
                    PortfolioFormat.Money(value, snapshot.BaseCurrency),
                    PortfolioFormat.Percent(value / total.Value * 100m));
            });
    }
}
