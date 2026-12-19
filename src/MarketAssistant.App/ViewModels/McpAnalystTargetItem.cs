using CommunityToolkit.Mvvm.ComponentModel;

namespace MarketAssistant.ViewModels;

/// <summary>
/// MCP 服务器「供分析师使用」的勾选项。<see cref="Id"/> 是分析师类名（与 <c>EnabledAnalystRoles</c> 的键一致），
/// 展示名与说明来自分析师类型上的特性。
/// </summary>
public partial class McpAnalystTargetItem : ObservableObject
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isSelected;
}
