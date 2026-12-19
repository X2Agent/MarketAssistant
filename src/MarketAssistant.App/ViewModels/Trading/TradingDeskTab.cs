using CommunityToolkit.Mvvm.ComponentModel;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>交易台的页签；声明顺序就是页签栏的显示顺序。</summary>
public enum TradingDeskTab
{
    Portfolio,
    Radar,
    Run
}

/// <summary>
/// 套利雷达页内的三个分段：机会（本次扫描结果）/ 战绩（满足告警条件的资金费类机会满 7 天后的核对）/ 估算与告警（费率、高级假设与告警阈值）。
/// 战绩只检验虚拟币的资金费类机会，所以分段条随雷达页签一起仅 Crypto 出现。
/// 估算与告警与机会共用同一个 ViewModel，只换视图。
/// </summary>
public enum RadarSegment
{
    Opportunities,
    Records,
    Settings
}

/// <summary>
/// 策略运行页的五个分段：策略（建与启停）/ 持仓与挂单（承担的风险）/ 成交记录（执行结果）/ 对冲组（跨两个环境的对冲仓位与复盘）/ 风控（所有策略共用的限额）。
/// 状态条固定在分段条之上，分段只切下面的内容；ViewModel 随策略运行页签一次创建，风控与策略共用 StrategyConfigViewModel。
/// 对冲组不属于任何一个环境，所以它的 ViewModel 在交易台里只有一个，不随环境筛选条切换。
/// </summary>
public enum RunSegment
{
    Strategies,
    Positions,
    Records,
    Hedges,
    Risk
}

/// <summary>页签栏上的一项，选中态由交易台统一维护。</summary>
public sealed partial class TradingDeskTabItem(TradingDeskTab tab, string title) : ObservableObject
{
    public TradingDeskTab Tab { get; } = tab;

    public string Title { get; } = title;

    [ObservableProperty]
    private bool _isSelected;
}
