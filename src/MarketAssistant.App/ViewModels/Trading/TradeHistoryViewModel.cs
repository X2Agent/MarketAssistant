using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>单个交易环境的成交记录与绩效，绑定一个固定环境的运行时。</summary>
public partial class TradeHistoryViewModel : ViewModelBase
{
    private readonly TradingDataService _dataService;
    private readonly StrategyPerformanceService _performanceService;

    /// <summary>本页绑定的交易环境。</summary>
    public TradingEnvironment Environment { get; }

    public ObservableCollection<TradeRecord> Records { get; } = [];

    [ObservableProperty] private string _filterSymbol = string.Empty;
    [ObservableProperty] private DailyStats _todayStats = new();

    public TradeHistoryViewModel(TradingVenueRuntime runtime, ILogger<TradeHistoryViewModel> logger)
        : base(logger)
    {
        Environment = runtime.Environment;
        _dataService = runtime.DataService;
        _performanceService = runtime.Performance;
        EmptyMessage = "暂无交易记录";
        SetRetryCommand(RefreshAsync);
        _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync(async _ =>
        {
            // 绩效统计走本地数据库且自行隔离失败，先于成交记录加载，记录加载失败时绩效卡仍是确定的状态
            await LoadPerformanceAsync();

            var symbol = string.IsNullOrWhiteSpace(FilterSymbol) ? null : FilterSymbol.Trim().ToUpperInvariant();
            var records = await _dataService.GetTradeRecordsAsync(symbol: symbol, limit: 100);

            Records.Clear();
            foreach (var r in records)
                Records.Add(r);

            TodayStats = await _dataService.GetTodayStatsAsync();

            return Records.Count > 0;
        }, "加载交易历史");
    }

    [RelayCommand]
    private async Task FilterAsync()
    {
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ClearFilterAsync()
    {
        FilterSymbol = string.Empty;
        await RefreshAsync();
    }
}
