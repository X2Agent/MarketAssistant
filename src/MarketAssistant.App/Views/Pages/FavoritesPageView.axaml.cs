using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.ViewModels;

namespace MarketAssistant.Views.Pages;

public partial class FavoritesPageView : UserControl
{
    public FavoritesPageView()
    {
        InitializeComponent();

        // 隧道阶段先于 DataGrid 自带的「Enter = 下移一行」：冒泡阶段 DataGrid 已把选中项移到下一行并标记事件已处理
        AssetsGrid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// 表格视图行双击：进入标的详情（与卡片激活行为一致）。
    /// </summary>
    private void OnGridRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is DataGrid grid &&
            grid.SelectedItem is AssetInfo asset &&
            DataContext is FavoritesPageViewModel viewModel)
        {
            viewModel.SelectFavoriteAssetCommand?.Execute(asset);
        }
    }

    /// <summary>
    /// 表格视图的键盘路径：方向键选中行后按 Enter 进入详情，与双击同一入口。
    /// 行内按钮（移出自选）自己处理 Enter，这里不拦截。
    /// </summary>
    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.Source is Button)
        {
            return;
        }

        if (sender is DataGrid { SelectedItem: AssetInfo asset } &&
            DataContext is FavoritesPageViewModel viewModel)
        {
            viewModel.SelectFavoriteAssetCommand.Execute(asset);
            e.Handled = true;
        }
    }
}
