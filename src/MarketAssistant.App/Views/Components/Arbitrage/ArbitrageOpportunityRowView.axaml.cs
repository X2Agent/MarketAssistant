using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Arbitrage;

/// <summary>
/// 只读的套利雷达机会行（CEX-DEX 价差）。DataContext 为 <see cref="MarketAssistant.Applications.Arbitrage.ArbitrageOpportunity"/>。
/// 资金费类机会用带对冲入口的 <see cref="HedgeableOpportunityRowView"/>。
/// </summary>
public partial class ArbitrageOpportunityRowView : UserControl
{
    public ArbitrageOpportunityRowView()
    {
        InitializeComponent();
    }
}
