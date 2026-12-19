using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Coachlight.Avalonia;
using Coachlight.Avalonia.Building;
using Coachlight.Avalonia.Controller;
using Coachlight.Avalonia.Enums;
using Coachlight.Avalonia.Models;
using Coachlight.Avalonia.Targeting;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using System.ComponentModel;

namespace MarketAssistant.Views.Windows;

/// <summary>在主窗口上播放功能导览：先速览左侧导航，再自动进入设置页逐项介绍配置入口；不修改任何配置。</summary>
internal static class MainWindowTour
{
    private const string GeneralSettingsTarget = "SettingsGeneral";

    private static readonly Dictionary<Window, TourSession> ActiveSessions = [];

    internal static void Start(Window window, MainTourProgressStore progressStore, bool force)
    {
        if (window.DataContext is not MainWindowViewModel viewModel || ActiveSessions.ContainsKey(window))
            return;

        var tour = BuildTour(window, viewModel, progressStore);
        var session = new TourSession(window, viewModel, tour, progressStore, force);
        ActiveSessions.Add(window, session);
        session.Start();
    }

    private static Tour BuildTour(Window window, MainWindowViewModel viewModel, MainTourProgressStore progressStore)
    {
        var builder = TourBuilder.Create(MainTourProgressStore.TourId)
            .Labels(new TourLabels
            {
                Skip = "跳过导览",
                Back = "上一步",
                Next = "下一步",
                Done = "开始使用",
            })
            .Coachmark(() => FindNavigationItem(window, "MarketSwitch"), step => step
                .Title("先熟悉工作区")
                .Text($"导览只介绍入口，不会修改配置或发起分析。当前为{viewModel.CurrentMarketText}，点击这里可以切换市场，左侧导航会随市场调整。")
                .Placement(Side.Right)
                .Interactive(false))
            .Coachmark(() => window.FindControl<ListBox>("MainNavigationList"), step => step
                .Title("左侧导航")
                .Text(DescribeMainNavigation(viewModel))
                .Placement(Side.Right)
                .Interactive(false))
            .Coachmark(() => FindNavigationItem(window, MainNavigationKeys.Settings), step => step
                .Title("设置")
                .Text("模型与 API Key、主题与通知、市场偏好、知识库、分析师角色都在设置页配置。接下来逐项介绍，导览会自动进入设置页。")
                .Placement(Side.Right)
                .Interactive(false));

        AddSettingsStep(builder, window, viewModel, GeneralSettingsTarget, "通用设置",
            "主题、通知、每日 AI 简报（需手动生成，会产生模型费用）、告警中心与免打扰时段、飞书推送、日志文件路径都在这里。",
            entersSettingsPage: true);
        AddSettingsStep(builder, window, viewModel, "SettingsModels", "模型与服务",
            "服务商、API Key、API Base URL、模型 ID，以及嵌入模型、Web Search 和 MCP 服务。发起 AI 分析前先在这里配好模型。");
        AddSettingsStep(builder, window, viewModel, "SettingsMarket", "市场与偏好",
            "市场类型、ZhiTu API 令牌、CoinGecko API 密钥，以及风险承受能力和投资期限。");
        AddSettingsStep(builder, window, viewModel, "SettingsKnowledge", "知识库设置",
            "选择本地知识目录，把其中的 PDF、DOCX 和 Markdown 文档向量化。");
        AddSettingsStep(builder, window, viewModel, "SettingsAnalysts", "市场分析师角色设置",
            "勾选参与分析的分析师角色；开启「为每个分析师单独指定模型」后，可以为单个角色指定模型。");
        AddSettingsStep(builder, window, viewModel, "SettingsFooter", "保存与重置",
            "主题切换即时生效，其他修改点击「保存」后生效；「重置」会立即恢复默认设置。",
            Side.Top);

        return builder
            .OnCompleted(() => progressStore.MarkCompleted(MainTourProgressStore.TourId))
            .OnSkipped(() => progressStore.MarkCompleted(MainTourProgressStore.TourId))
            .Build();
    }

    /// <summary>追加一个设置页内的步骤。目标在进入设置页后才出现在可视树中，因此不能按“目标缺失”跳过。</summary>
    private static void AddSettingsStep(
        TourBuilder builder,
        Window window,
        MainWindowViewModel viewModel,
        string targetId,
        string title,
        string text,
        Side placement = Side.Auto,
        bool entersSettingsPage = false)
    {
        builder.Coachmark(targetId, step => step
            .Title(title)
            .Text(text)
            .Placement(placement)
            .SkipIfMissing(false)
            .Interactive(false)
            .OnEnter(() =>
            {
                if (entersSettingsPage)
                    SelectNavigationRoot(viewModel, MainNavigationKeys.Settings);
                BringTargetIntoView(window, targetId);
            }));
    }

    private static string DescribeMainNavigation(MainWindowViewModel viewModel)
    {
        if (viewModel.IsPredictionMarket)
            return "预测市场使用公共只读数据，在这里浏览事件并发起 AI 决策分析。";

        var pages = viewModel.IsCryptoMarket
            ? "首页看行情、快讯与热门资产；自选收藏关注对象；交易台包含资产总览、套利雷达与策略运行；告警负责价格与指标提醒；AI 选币按趋势、动量、链上与情绪条件筛选虚拟币。"
            : "首页看行情、快讯与热门资产；自选收藏关注的股票；告警负责价格与指标提醒；AI 选股按行情、财务、估值与新闻条件筛选股票。";
        return pages + "点击任一项即可进入对应页面。";
    }

    private static Control? FindNavigationItem(Window window, string navigationKey)
    {
        if (navigationKey == "MarketSwitch")
            return window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => Coachmark.GetId(button) == navigationKey);

        var bottomList = window.FindControl<ListBox>("BottomNavigationList");
        var mainList = window.FindControl<ListBox>("MainNavigationList");
        var (list, navigation) = FindNavigation(bottomList, navigationKey) ?? FindNavigation(mainList, navigationKey) ?? default;
        if (list is null || navigation is null)
            return null;

        list.ScrollIntoView(navigation);
        list.UpdateLayout();
        return list.ContainerFromItem(navigation) as Control
            ?? list.GetVisualDescendants()
                .OfType<ListBoxItem>()
                .FirstOrDefault(item => ReferenceEquals(item.DataContext, navigation));
    }

    private static (ListBox List, NavigationItemViewModel Item)? FindNavigation(ListBox? list, string navigationKey)
    {
        var item = list?.Items.OfType<NavigationItemViewModel>()
            .FirstOrDefault(navigation => navigation.NavigationKey == navigationKey);
        return list is not null && item is not null ? (list, item) : null;
    }

    /// <summary>选中指定的根导航项，与用户点击左侧导航走同一条路径；该项已选中时不会重复导航。</summary>
    private static void SelectNavigationRoot(MainWindowViewModel viewModel, string navigationKey)
    {
        var mainItem = viewModel.MainNavigationItems.FirstOrDefault(item => item.NavigationKey == navigationKey);
        if (mainItem is not null)
        {
            viewModel.SelectedMainNavigationItem = mainItem;
            return;
        }

        var bottomItem = viewModel.BottomNavigationItems.FirstOrDefault(item => item.NavigationKey == navigationKey);
        if (bottomItem is not null)
            viewModel.SelectedBottomNavigationItem = bottomItem;
    }

    /// <summary>把导览目标滚动进视口；目标所在页面刚切换、尚未完成布局时，等下一次布局完成再滚动。</summary>
    private static void BringTargetIntoView(Window window, string targetId)
    {
        if (FindLaidOutTarget(window, targetId) is { } target)
        {
            target.BringIntoView();
            return;
        }

        void OnLayoutUpdated(object? sender, EventArgs e)
        {
            window.LayoutUpdated -= OnLayoutUpdated;
            FindLaidOutTarget(window, targetId)?.BringIntoView();
        }

        window.LayoutUpdated += OnLayoutUpdated;
    }

    private static Control? FindLaidOutTarget(Window window, string targetId)
    {
        return window.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control => Coachmark.GetId(control) == targetId && control.IsEffectivelyVisible && control.IsArrangeValid);
    }

    private sealed class TourSession
    {
        private readonly Window _window;
        private readonly MainWindowViewModel _viewModel;
        private readonly Tour _tour;
        private readonly MainTourProgressStore _progressStore;
        private readonly bool _force;
        private readonly string? _originalNavigationKey;
        private readonly NavigationScrollPosition[] _scrollPositions;
        private TourController? _controller;
        private bool _finished;

        public TourSession(
            Window window,
            MainWindowViewModel viewModel,
            Tour tour,
            MainTourProgressStore progressStore,
            bool force)
        {
            _window = window;
            _viewModel = viewModel;
            _tour = tour;
            _progressStore = progressStore;
            _force = force;
            _originalNavigationKey = (viewModel.SelectedMainNavigationItem ?? viewModel.SelectedBottomNavigationItem)?.NavigationKey;
            _scrollPositions =
            [
                NavigationScrollPosition.Capture(window.FindControl<ListBox>("MainNavigationList")),
                NavigationScrollPosition.Capture(window.FindControl<ListBox>("BottomNavigationList"))
            ];
        }

        public void Start()
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _window.Closed += OnWindowClosed;
            _controller = _window.StartTour(_tour, _progressStore, _force);
            if (_controller is null)
            {
                Finish();
                return;
            }

            _controller.Ended += OnTourEnded;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsCryptoMarket) && _controller?.IsActive == true)
                _controller.Stop();
        }

        private void OnWindowClosed(object? sender, EventArgs e) => Finish();

        private void OnTourEnded(object? sender, TourEndReason reason) => Finish(reason);

        private void Finish(TourEndReason? reason = null)
        {
            if (_finished)
                return;

            _finished = true;
            if (_controller is not null)
                _controller.Ended -= OnTourEnded;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _window.Closed -= OnWindowClosed;

            foreach (var position in _scrollPositions)
                position.Restore();

            ActiveSessions.Remove(_window);

            // 跳过视为取消：回到导览开始前的页面；正常完成则停留在设置页并回到页首，方便按引导继续配置模型
            if (reason == TourEndReason.Skipped)
            {
                if (_originalNavigationKey is not null)
                    SelectNavigationRoot(_viewModel, _originalNavigationKey);
            }
            else if (reason == TourEndReason.Completed)
            {
                BringTargetIntoView(_window, GeneralSettingsTarget);
            }
        }
    }

    private sealed class NavigationScrollPosition(ScrollViewer? scrollViewer, Vector offset)
    {
        public static NavigationScrollPosition Capture(ListBox? list)
        {
            var scrollViewer = list?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            return new NavigationScrollPosition(scrollViewer, scrollViewer?.Offset ?? default);
        }

        public void Restore()
        {
            if (scrollViewer is not null)
                scrollViewer.Offset = offset;
        }
    }
}
