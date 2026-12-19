using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Trading;

/// <summary>
/// 交易记录行。DataContext 为 <see cref="MarketAssistant.Trading.Models.TradeRecord"/>，
/// 策略执行历史窗口使用，展示方向、类型、状态、已实现盈亏与成交明细；
/// 策略运行页的「成交记录」分段是 DataGrid 表格，两处字段的隐藏口径要一致。
/// </summary>
public partial class TradeRecordRowView : UserControl
{
    public TradeRecordRowView()
    {
        InitializeComponent();
    }
}
