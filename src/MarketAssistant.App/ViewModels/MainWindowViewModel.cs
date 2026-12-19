using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Notification;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace MarketAssistant.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    // 页面 ViewModel 由工厂在导航项点击时才实例化，避免构造主窗口时实例化全部页面
    private readonly IPageViewModelFactory _pageViewModelFactory;
    private readonly NavigationService _navigationService;
    private readonly MarketContext _marketContext;
    private readonly INotificationService _notificationService;
    private readonly IAlertCenterService _alertCenterService;
    private bool _isSynchronizingNavigationSelection;

    /// <summary>告警中心未读数（导航徽标）。AlertsChanged 时刷新。</summary>
    [ObservableProperty]
    private int _unreadAlertCount;

    /// <summary>是否存在未读告警（控制导航图标徽标可见性）。</summary>
    public bool HasUnreadAlerts => UnreadAlertCount > 0;

    partial void OnUnreadAlertCountChanged(int value)
        => OnPropertyChanged(nameof(HasUnreadAlerts));

    // 主导航与底部导航必须各自持有选中项：两个 ListBox 绑定同一属性时，
    // 任一选中变化会让另一个列表把 SelectedIndex 归 -1 并回写 null，导致侧栏高亮丢失
    [ObservableProperty]
    private NavigationItemViewModel? _selectedMainNavigationItem;

    [ObservableProperty]
    private NavigationItemViewModel? _selectedBottomNavigationItem;

    public ViewModelBase? CurrentPage => _navigationService.CurrentPage;
    public bool CanGoBack => _navigationService.CanGoBack;
    public string CurrentPageTitle => _navigationService.CurrentPage?.Title ?? string.Empty;

    public ObservableCollection<NavigationItemViewModel> MainNavigationItems { get; }

    public ObservableCollection<NavigationItemViewModel> BottomNavigationItems { get; }

    /// <summary>
    /// 当前市场类型显示文本
    /// </summary>
    public string CurrentMarketText => _marketContext.CurrentMarket switch
    {
        MarketType.AShare => "A股市场",
        MarketType.Crypto => "虚拟币市场",
        MarketType.Prediction => "预测市场",
        _ => string.Empty
    };

    /// <summary>
    /// 当前市场简短名称（导航栏切换芯片用，72px 轨道内完整显示）
    /// </summary>
    public string CurrentMarketShortText => _marketContext.CurrentMarket switch
    {
        MarketType.AShare => "A股",
        MarketType.Crypto => "虚拟币",
        MarketType.Prediction => "预测",
        _ => string.Empty
    };

    /// <summary>
    /// 当前是否为 A 股市场（用于顶栏分段切换器视觉状态）
    /// </summary>
    public bool IsAShareMarket => _marketContext.CurrentMarket == MarketType.AShare;

    /// <summary>
    /// 当前是否为虚拟币市场（用于顶栏分段切换器视觉状态）
    /// </summary>
    public bool IsCryptoMarket => _marketContext.CurrentMarket == MarketType.Crypto;

    public bool IsPredictionMarket => _marketContext.CurrentMarket == MarketType.Prediction;

    public MainWindowViewModel(
        IPageViewModelFactory pageViewModelFactory,
        NavigationService navigationService,
        MarketContext marketContext,
        INotificationService notificationService,
        IAlertCenterService alertCenterService,
        ILogger<MainWindowViewModel>? logger = null)
        : base(logger)
    {
        _pageViewModelFactory = pageViewModelFactory;
        _navigationService = navigationService;
        _marketContext = marketContext;
        _notificationService = notificationService;
        _alertCenterService = alertCenterService;

        MainNavigationItems = [];
        BottomNavigationItems = [];
        RebuildNavigationItems();

        _navigationService.PropertyChanged += OnNavigationServicePropertyChanged;

        // 订阅告警中心：新告警/合并/已读时刷新导航未读徽标
        _alertCenterService.AlertsChanged += OnAlertsChanged;
        _ = RefreshUnreadAlertCountAsync();

        SubscribeToMarketChanges(_marketContext);

        // 默认导航到首页。选中项的变更回调负责实际导航，避免重复入栈。
        SelectedMainNavigationItem = MainNavigationItems[0];
    }

    /// <summary>告警集合变化回调：切回 UI 线程刷新未读数。</summary>
    private void OnAlertsChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshUnreadAlertCountAsync());
    }

    /// <summary>从告警中心拉取未读数并同步导航徽标，失败静默（不影响主流程）。</summary>
    private async Task RefreshUnreadAlertCountAsync()
    {
        try
        {
            UnreadAlertCount = await _alertCenterService.GetUnreadCountAsync(_marketContext.CurrentMarket);
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "刷新告警未读数失败");
        }

        // 切市场会重建导航集合（徽标状态被重置），每次刷新都重新定位告警项回填
        var alertItem = MainNavigationItems.FirstOrDefault(item => item.Title == "告警");
        if (alertItem != null)
            alertItem.HasUnreadBadge = UnreadAlertCount > 0;
    }

    protected override void OnMarketChanged(MarketType newMarket)
    {
        OnPropertyChanged(nameof(CurrentMarketText));
        OnPropertyChanged(nameof(CurrentMarketShortText));
        OnPropertyChanged(nameof(IsAShareMarket));
        OnPropertyChanged(nameof(IsCryptoMarket));
        OnPropertyChanged(nameof(IsPredictionMarket));
        RebuildNavigationItems();

        // 导航集合重建后徽标状态被重置，按当前未读数回填
        _ = RefreshUnreadAlertCountAsync();
    }

    private void RebuildNavigationItems()
    {
        _isSynchronizingNavigationSelection = true;
        try
        {
            MainNavigationItems.Clear();
            BottomNavigationItems.Clear();

            if (IsPredictionMarket)
            {
                MainNavigationItems.Add(new NavigationItemViewModel(
                    MainNavigationKeys.Prediction,
                    "预测市场",
                    "avares://MarketAssistant/Assets/Images/tab_analysis.svg",
                    "avares://MarketAssistant/Assets/Images/tab_analysis_on.svg",
                    () => _pageViewModelFactory.Create<PredictionMarketsPageViewModel>()));
            }
            else
            {
                MainNavigationItems.Add(new NavigationItemViewModel(MainNavigationKeys.Home, "首页", "avares://MarketAssistant/Assets/Images/tab_home.svg", "avares://MarketAssistant/Assets/Images/tab_home_on.svg", () => _pageViewModelFactory.Create<HomePageViewModel>()));
            }
            if (!IsPredictionMarket)
            {
                MainNavigationItems.Add(new NavigationItemViewModel("Favorites", "自选", "avares://MarketAssistant/Assets/Images/tab_favorites.svg", "avares://MarketAssistant/Assets/Images/tab_favorites_on.svg", () => _pageViewModelFactory.Create<FavoritesPageViewModel>()));
                var isCryptoMarket = IsCryptoMarket;
                // 交易台（资产总览、套利雷达、策略运行）只在虚拟币市场可达：A 股没有交易能力也没有资产数据来源，
                // 预测市场是公共只读数据。Title 是根导航标识（切换市场时按它回定位）；
                // A 股没有该项，停留在交易台时切换市场会自动回退首页（见 SwitchToMarket）。
                if (isCryptoMarket)
                {
                    MainNavigationItems.Add(new NavigationItemViewModel(
                        MainNavigationKeys.Trading,
                        "交易台",
                        "avares://MarketAssistant/Assets/Images/tab_trading.svg",
                        "avares://MarketAssistant/Assets/Images/tab_trading_on.svg",
                        () => _pageViewModelFactory.Create<TradingDeskPageViewModel>()));
                }
                MainNavigationItems.Add(new NavigationItemViewModel(MainNavigationKeys.Alert, "告警", "avares://MarketAssistant/Assets/Images/tab_alert.svg", "avares://MarketAssistant/Assets/Images/tab_alert_on.svg", () => _pageViewModelFactory.Create<PriceAlertPageViewModel>()));
                // Title 是根导航标识（切换市场时按它回定位），Label 才随市场变化：
                // 页面本身已有 Crypto → 选币 的完整文案与工作流分支，导航文案必须跟上，否则虚拟币市场仍显示「AI选股」。
                MainNavigationItems.Add(new NavigationItemViewModel(
                    MainNavigationKeys.AssetSelection,
                    "AI选股",
                    "avares://MarketAssistant/Assets/Images/tab_analysis.svg",
                    "avares://MarketAssistant/Assets/Images/tab_analysis_on.svg",
                    () => _pageViewModelFactory.Create<AssetSelectionPageViewModel>(),
                    label: isCryptoMarket ? "AI选币" : "AI选股"));
            }

            // 底部固定：设置 / 关于（对齐原型 sidebar nav-bot）
            BottomNavigationItems.Add(new NavigationItemViewModel(MainNavigationKeys.Settings, "设置", "avares://MarketAssistant/Assets/Images/tab_settings.svg", "avares://MarketAssistant/Assets/Images/tab_settings_on.svg", () => _pageViewModelFactory.Create<SettingsPageViewModel>()));
            BottomNavigationItems.Add(new NavigationItemViewModel("About", "关于", "avares://MarketAssistant/Assets/Images/tab_about.svg", "avares://MarketAssistant/Assets/Images/tab_about_on.svg", () => _pageViewModelFactory.Create<AboutPageViewModel>()));
#if DEBUG
            // 仅 Debug 构建：分析师卡片预览页（示例回复经真实解析器链渲染），Release 不出现该入口
            BottomNavigationItems.Add(new NavigationItemViewModel("CardPreview", "卡片预览", "avares://MarketAssistant/Assets/Images/tab_analysis.svg", "avares://MarketAssistant/Assets/Images/tab_analysis_on.svg", () => _pageViewModelFactory.Create<Demo.CardPreviewViewModel>()));
#endif

            SyncNavigationSelectionToRootTitle();
        }
        finally
        {
            _isSynchronizingNavigationSelection = false;
        }
    }

    private void SyncNavigationSelectionToRootTitle()
    {
        var rootTitle = _navigationService.CurrentRootNavigationItemTitle;
        if (rootTitle == null)
            return;

        _isSynchronizingNavigationSelection = true;
        try
        {
            var mainItem = MainNavigationItems.FirstOrDefault(item => item.Title == rootTitle);
            SelectedMainNavigationItem = mainItem;
            SelectedBottomNavigationItem = mainItem == null
                ? BottomNavigationItems.FirstOrDefault(item => item.Title == rootTitle)
                : null;
        }
        finally
        {
            _isSynchronizingNavigationSelection = false;
        }
    }

    private void OnNavigationServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NavigationService.CurrentPage))
        {
            OnPropertyChanged(nameof(CurrentPage));
            OnPropertyChanged(nameof(CurrentPageTitle));
        }
        else if (e.PropertyName == nameof(NavigationService.CanGoBack))
        {
            OnPropertyChanged(nameof(CanGoBack));
        }
        else if (e.PropertyName == nameof(NavigationService.CurrentRootNavigationItemTitle))
        {
            SyncNavigationSelectionToRootTitle();
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigationService.GoBack();
    }

    /// <summary>
    /// 切换市场命令（Logo点击或Ctrl+M快捷键）
    /// </summary>
    [RelayCommand]
    private void ToggleMarket()
    {
        var newMarket = _marketContext.CurrentMarket switch
        {
            MarketType.AShare => MarketType.Crypto,
            MarketType.Crypto => MarketType.Prediction,
            _ => MarketType.AShare
        };

        SwitchToMarket(newMarket);
    }

    /// <summary>
    /// 按指定市场切换（顶栏分段切换器使用）
    /// </summary>
    [RelayCommand]
    private void SwitchMarket(MarketType market)
    {
        if (_marketContext.CurrentMarket == market)
            return;

        SwitchToMarket(market);
    }

    /// <summary>
    /// 执行市场切换、提示并刷新当前页面
    /// </summary>
    private void SwitchToMarket(MarketType newMarket)
    {
        // 切市场会触发导航集合重建（Clear 使 ListBox 清空选中并回写 null），
        // 必须先把当前页标题缓存到局部变量，切完按标题重新定位并导航
        var currentTitle = SelectedMainNavigationItem?.Title ?? SelectedBottomNavigationItem?.Title;

        _marketContext.SwitchMarket(newMarket);

        var marketName = newMarket switch
        {
            MarketType.AShare => "A股市场",
            MarketType.Crypto => "虚拟币市场",
            MarketType.Prediction => "预测市场",
            _ => newMarket.ToString()
        };
        _notificationService.ShowSuccess($"已切换到{marketName}");

        Logger?.LogInformation("市场已切换到: {Market} ({MarketName})", newMarket, marketName);

        // 按标题重新定位导航项：没有对应项（或当前没有选中项）时回退到首页
        var target = currentTitle != null
            ? MainNavigationItems.FirstOrDefault(item => item.Title == currentTitle)
              ?? BottomNavigationItems.FirstOrDefault(item => item.Title == currentTitle)
            : null;
        target ??= MainNavigationItems[0];

        var viewModel = target.CreateViewModel();
        _navigationService.NavigateToRoot(viewModel, target.Title);

        // 同步两个列表的选中态（NavigateToRoot 会经 NavigationService 事件同步，此处兜底显式设置）
        _isSynchronizingNavigationSelection = true;
        try
        {
            SelectedMainNavigationItem = MainNavigationItems.Contains(target) ? target : null;
            SelectedBottomNavigationItem = BottomNavigationItems.Contains(target) ? target : null;
        }
        finally
        {
            _isSynchronizingNavigationSelection = false;
        }
    }

    partial void OnSelectedMainNavigationItemChanged(NavigationItemViewModel? value)
        => OnNavigationItemSelected(value);

    partial void OnSelectedBottomNavigationItemChanged(NavigationItemViewModel? value)
        => OnNavigationItemSelected(value);

    private void OnNavigationItemSelected(NavigationItemViewModel? value)
    {
        if (value is null || _isSynchronizingNavigationSelection)
            return;

        // 避免重复导航
        if (_navigationService.CurrentRootNavigationItemTitle == value.Title)
            return;

        var viewModel = value.CreateViewModel();
        _navigationService.NavigateToRoot(viewModel, value.Title);
    }
}

/// <summary>主窗口内置导航项的稳定身份；展示标题与市场标签可以变化。</summary>
public static class MainNavigationKeys
{
    public const string Home = "Home";
    public const string Trading = "Trading";
    public const string Alert = "Alert";
    public const string AssetSelection = "AssetSelection";
    public const string Prediction = "Prediction";
    public const string Settings = "Settings";
}

public class NavigationItemViewModel(string navigationKey, string title, string iconPath, string selectedIconPath, Func<ViewModelBase> createViewModel, string? label = null) : ViewModelBase
{
    /// <summary>与语言和市场文案无关的稳定导航身份，供功能导览等外部定位使用。</summary>
    public string NavigationKey { get; } = navigationKey;

    /// <summary>现有导航服务使用的根标题；新增代码应优先使用 <see cref="NavigationKey"/>。</summary>
    public override string Title { get; } = title;

    /// <summary>导航栏展示文案，默认与 <see cref="Title"/> 相同；市场相关入口（如 AI 选股 / 选币）可覆盖。</summary>
    public string Label { get; } = label ?? title;

    public string IconPath { get; } = iconPath;
    public string SelectedIconPath { get; } = selectedIconPath;
    public Func<ViewModelBase> CreateViewModel { get; } = createViewModel;

    /// <summary>是否显示未读徽标（仅告警导航项在存在未读告警时为 true）。</summary>
    private bool _hasUnreadBadge;
    public bool HasUnreadBadge
    {
        get => _hasUnreadBadge;
        set => SetProperty(ref _hasUnreadBadge, value);
    }
}
