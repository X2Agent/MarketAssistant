using Avalonia.Controls;

namespace MarketAssistant.Views.Components.Arbitrage;

/// <summary>
/// 套利雷达的「估算与告警」分段。DataContext 为 <see cref="MarketAssistant.ViewModels.ArbitrageRadarPageViewModel"/>，
/// 与「机会」分段共用同一个实例：设置立即写入用户设置，下一次扫描生效。
/// </summary>
public partial class ArbitrageRadarSettingsView : UserControl
{
    public ArbitrageRadarSettingsView()
    {
        InitializeComponent();
    }
}