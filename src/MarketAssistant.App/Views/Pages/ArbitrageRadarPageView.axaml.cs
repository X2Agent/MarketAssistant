using Avalonia.Controls;

namespace MarketAssistant.Views.Pages;

/// <summary>
/// 套利雷达页签（交易台，仅虚拟币市场）。DataContext 为 <see cref="MarketAssistant.ViewModels.ArbitrageRadarPageViewModel"/>。
/// </summary>
public partial class ArbitrageRadarPageView : UserControl
{
    public ArbitrageRadarPageView()
    {
        InitializeComponent();
    }
}
