using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Arbitrage;

/// <summary>
/// 套利雷达机会的正文。DataContext 为 <see cref="MarketAssistant.Applications.Arbitrage.ArbitrageOpportunity"/>，
/// 展示净值、两条腿的组合与折叠的成本分解 / 风险 / 数据来源。
/// </summary>
public partial class ArbitrageOpportunityContent : UserControl
{
    public ArbitrageOpportunityContent()
    {
        InitializeComponent();
    }
}
