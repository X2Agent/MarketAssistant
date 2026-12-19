using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Trading;

/// <summary>
/// 对冲组行（持有中与已结束共用）。DataContext 为 <see cref="MarketAssistant.ViewModels.Trading.HedgeGroupRowViewModel"/>，
/// 展示两条腿、监控读数或复盘数字，以及平仓与孤腿处理入口。
/// </summary>
public partial class HedgeGroupRowView : UserControl
{
    public HedgeGroupRowView()
    {
        InitializeComponent();
    }
}
