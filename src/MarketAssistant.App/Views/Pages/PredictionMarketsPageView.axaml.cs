using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MarketAssistant.ViewModels;

namespace MarketAssistant.Views.Pages;

public partial class PredictionMarketsPageView : UserControl
{
    /// <summary>滚轮每格横向滚动距离（像素）</summary>
    private const double WheelHorizontalStep = 50;

    public PredictionMarketsPageView()
    {
        InitializeComponent();

        // 分类条仅有横向内容：在隧道阶段把纵向滚轮翻译为横向偏移并标记 Handled，
        // 抢在 ScrollContentPresenter 原生处理之前，避免两种行为叠加导致双倍滚动。
        CategoryScroller.AddHandler(
            PointerWheelChangedEvent,
            CategoryScroller_PointerWheelChanged,
            RoutingStrategies.Tunnel);
    }

    /// <summary>分类条滚轮处理：纵向滚轮转为横向滚动；带横向增量（如 Shift+滚轮）时交给原生处理</summary>
    private void CategoryScroller_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller || e.Delta.X != 0)
            return;

        if (scroller.Extent.Width - scroller.Viewport.Width <= 0)
            return;

        scroller.Offset = new Vector(scroller.Offset.X - e.Delta.Y * WheelHorizontalStep, scroller.Offset.Y);
        e.Handled = true;
    }

    /// <summary>下拉刷新：等列表重新加载完成再收起刷新指示器。</summary>
    private async void OnRefreshRequested(object? sender, RefreshRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (DataContext is PredictionMarketsPageViewModel viewModel)
                await viewModel.SearchEventsCommand.ExecuteAsync(null);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is PredictionMarketsPageViewModel viewModel)
        {
            viewModel.SearchEventsCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnEventSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (EventsList.SelectedItem is PredictionEventRow row &&
            DataContext is PredictionMarketsPageViewModel viewModel)
        {
            viewModel.OpenEventCommand.Execute(row);
        }
    }

    private void OnChatDrawerScrimTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is PredictionMarketsPageViewModel viewModel && viewModel.ToggleChatSidebarCommand.CanExecute(null))
        {
            viewModel.ToggleChatSidebarCommand.Execute(null);
        }

        e.Handled = true;
    }
}
