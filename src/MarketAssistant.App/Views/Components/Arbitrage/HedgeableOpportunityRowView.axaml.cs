using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Arbitrage;

/// <summary>
/// 带对冲入口的套利雷达机会行（资金费类）。DataContext 为 <see cref="MarketAssistant.ViewModels.ArbitrageOpportunityRow"/>。
/// </summary>
public partial class HedgeableOpportunityRowView : UserControl
{
    public HedgeableOpportunityRowView()
    {
        InitializeComponent();
    }
}
