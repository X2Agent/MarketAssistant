using Avalonia.Controls;

namespace MarketAssistant.Views.Pages;

/// <summary>
/// 信号战绩分段（交易台「复盘」页签，仅虚拟币市场）。DataContext 为 <see cref="MarketAssistant.ViewModels.TrackRecordPageViewModel"/>。
/// </summary>
public partial class TrackRecordPageView : UserControl
{
    public TrackRecordPageView()
    {
        InitializeComponent();
    }
}
