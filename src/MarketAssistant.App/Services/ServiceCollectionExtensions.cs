using MarketAssistant.Infrastructure.AdaptiveCards;
using MarketAssistant.Infrastructure.AdaptiveCards.Parsers;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Navigation;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.ViewModels;
using MarketAssistant.ViewModels.Demo;
using MarketAssistant.ViewModels.Home;
using MarketAssistant.ViewModels.Trading;

namespace MarketAssistant.Services;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        // 注册所有业务服务（非 UI 层，来自 App.Services）
        services.AddBusinessServices();

        // 注册 Avalonia 平台特定服务
        // 对话框/窗口服务共用同一单例：IWindowService 依赖 DialogService 内的
        // 已开窗口状态做重复打开防护，拆成两个实例会失去该状态
        services.AddSingleton<DialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogService>());
        services.AddSingleton<IWindowService>(sp => sp.GetRequiredService<DialogService>());
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<NavigationService>();

        // AdaptiveCard 解析器责任链（解析器实现位于本工程 Infrastructure/AdaptiveCards/Parsers）
        services.AddSingleton<IJsonToAdaptiveCardParser, CoordinatorCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, FinancialCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, FundamentalCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, SentimentCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, NewsCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, TechnicalCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, CryptoMetricsCardParser>();
        services.AddSingleton<IJsonToAdaptiveCardParser, OnChainCardParser>();

        // AdaptiveCard 转换器（依赖上方注册的解析器责任链）
        services.AddSingleton<AdaptiveCardConverter>();

        // 注册全局异常处理器（Singleton，由 DI 创建实例）
        services.AddSingleton<GlobalExceptionHandler>();

        // 应用级交易确认：订阅 TradingRuntimes.ConfirmationRequested 并弹全局对话框，
        // 使 HITL 确认不依赖交易监控页存活（单例构造即接管订阅）
        services.AddSingleton<TradeConfirmationService>();

        // 对冲开仓的批准入口：订阅 HedgeGroupService.ConfirmationRequested，同样不依赖页面存活
        services.AddSingleton<HedgeConfirmationService>();

        return services;
    }

    public static IServiceCollection AddViewModels(this IServiceCollection services)
    {
        // 页面 ViewModel 工厂：导航项点击时才实例化页面（配合 MainWindowViewModel 去服务定位）
        services.AddSingleton<IPageViewModelFactory, PageViewModelFactory>();

        services.AddTransient<MainWindowViewModel>();
        services.AddSingleton<MainTourProgressStore>();

        services.AddTransient<HomePageViewModel>();
        services.AddTransient<FavoritesPageViewModel>();
        services.AddTransient<PortfolioPageViewModel>();
        services.AddTransient<PriceAlertPageViewModel>();
        services.AddTransient<AssetSelectionPageViewModel>();
        services.AddTransient<PredictionMarketsPageViewModel>();
        services.AddTransient<ArbitrageRadarPageViewModel>();
        services.AddTransient<RadarRecordPageViewModel>();
        services.AddTransient<SettingsPageViewModel>();
        services.AddTransient<AboutPageViewModel>();
        services.AddTransient<MCPConfigPageViewModel>();
        services.AddTransient<AssetPageViewModel>();

        services.AddTransient<HomeSearchViewModel>();
        services.AddTransient<HotAssetsViewModel>();
        services.AddTransient<RecentAssetsViewModel>();
        services.AddTransient<TelegraphNewsViewModel>();
        services.AddTransient<IndexTickerBarViewModel>();

        // 简报为纯手动生成（构造时仅读当天缓存，不触发模型调用），Singleton 可避免
        // 反复进出首页重复读库。其余首页子 ViewModel 无此状态，维持 Transient。
        services.AddSingleton<DailyBriefingViewModel>();

        services.AddTransient<AgentAnalysisViewModel>();
        services.AddTransient<AnalysisReportViewModel>();
        services.AddTransient<ChatSidebarViewModel>();

        // 交易台的各页签 ViewModel 由它经页面工厂在第一次选中时创建
        services.AddTransient<TradingDeskPageViewModel>();
        // 对冲组跨两个交易环境，不绑定某个环境的运行时，所以与交易台同样由容器解析，交易台里只创建一个
        services.AddTransient<HedgeGroupsViewModel>();
        // 策略配置 / 交易监控 / 成交记录绑定某个交易环境的运行时（TradingVenueRuntime），由交易台经
        // IPageViewModelFactory.Create<T>(runtime) 按环境创建，不在容器里注册
        services.AddTransient<BalanceDetailPageViewModel>();
        services.AddTransient<ApiKeyConfigViewModel>();
        services.AddTransient<WatchAddressPageViewModel>();

        // 卡片预览页：页面本身在所有配置下编译（Avalonia 总会编译全部 axaml），仅导航入口受 #if DEBUG 限制
        services.AddTransient<CardPreviewViewModel>();

        return services;
    }
}
