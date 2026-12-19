using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using MarketAssistant.Views.Windows;
using Serilog;

namespace MarketAssistant;

public partial class App : Application
{
    // 应用启动期间用于解析少量根服务（异常处理器、主题设置、主窗口 ViewModel），
    // 业务层应通过构造函数注入获取依赖，不应直接访问此属性。
    public static IServiceProvider? ServiceProvider { get; private set; }
    private Window? _mainWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        ServiceProvider = Program.ConfigureServices();

        // 初始化全局异常处理器（由 DI 创建实例，避免静态工厂自行 new）
        GlobalExceptionHandler.Initialize(
            ServiceProvider.GetRequiredService<GlobalExceptionHandler>());

        // 绕过 Avalonia 上游缺陷：中文输入法按 Shift 提交拼音会重复插入文本，须在首个窗口显示前安装
        ImeCommitGuard.Install();

        // 后台服务延迟到后台线程激活：这批显式 resolve 只为让 DI 构造单例并完成事件订阅/启动后台循环，
        // 其中交易确认链与各环境交易运行时（TradeConfirmationService → TradingRuntimes → 各环境客户端
        // → TradingCredentialStore 的 PBKDF2 解密）在 UI 线程上耗时可达百毫秒级，放在首帧前会拖慢窗口显示。
        // 首帧后数百毫秒的延迟不影响任何功能：MarketMonitor 只在用户于交易台启用 / 创建策略时才启动（应用启动不自动恢复）、
        // PendingOrderTimeoutService 首扫在 15s 后、指标告警评估器首评在 30s 后。
        _ = Task.Run(ActivateBackgroundServicesAsync);

        var settingService = ServiceProvider.GetRequiredService<IUserSettingService>();
        RequestedThemeVariant = settingService.CurrentSetting.ThemeMode switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindowViewModel = ServiceProvider.GetRequiredService<MainWindowViewModel>();
            _mainWindow = new MainWindow
            {
                DataContext = mainWindowViewModel,
            };
            desktop.MainWindow = _mainWindow;
            _mainWindow.Opened += OnMainWindowOpened;
            WeakReferenceMessenger.Default.Register<ReopenMainTourMessage>(this, (_, _) => StartMainTour(force: true));

            // 配置关闭行为：最小化到托盘而不是退出
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            desktop.Exit += OnApplicationExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnMainWindowOpened(object? sender, EventArgs e)
    {
        if (_mainWindow is null)
            return;

        _mainWindow.Opened -= OnMainWindowOpened;
        StartMainTour(force: false);
    }

    private void StartMainTour(bool force)
    {
        if (_mainWindow is null || ServiceProvider is null)
            return;

        var progressStore = ServiceProvider.GetRequiredService<MainTourProgressStore>();
        MainWindowTour.Start(_mainWindow, progressStore, force);
    }

    /// <summary>
    /// 激活需显式 resolve 的后台服务单例（价格预警、告警中心、交易确认、指标告警、评级告警、各环境交易运行时）。
    /// 在后台线程执行以脱离首帧关键路径；整块捕获避免与应用退出清理竞态（ServiceProvider 已释放/置空）时
    /// 异常无人观察，经由 UnobservedTaskException 在未来某次 GC 时才弹出。
    /// </summary>
    private static async Task ActivateBackgroundServicesAsync()
    {
        var serviceProvider = ServiceProvider;
        if (serviceProvider == null)
            return;

        try
        {
            // 激活价格预警服务：后台完成规则加载和行情订阅；服务内部会让后续写操作等待初始化完成。
            // 显式观察故障：失败时记录日志并通知用户，而不是静默失效
            var priceAlertService = serviceProvider.GetRequiredService<PriceAlertService>();
            await InitializePriceAlertServiceAsync(priceAlertService);

            // 初始化统一告警中心：建 alert_events 表，确保启动后首个告警可立即落库
            await InitializeAlertCenterServiceAsync(
                serviceProvider.GetRequiredService<MarketAssistant.Applications.AlertCenter.IAlertCenterService>());

            // 激活 HITL 交易确认服务：DI 单例是惰性创建的，仅注册不会实例化，
            // 必须显式解析一次让构造函数完成对 TradingRuntimes.ConfirmationRequested 的订阅，
            // 否则自动交易的超阈值订单会因无订阅者被静默拒绝
            serviceProvider.GetRequiredService<MarketAssistant.Services.Trading.TradeConfirmationService>();

            // 激活对冲开仓确认服务：构造时订阅 HedgeGroupService.ConfirmationRequested，
            // 没有订阅者时 OpenAsync 会按 fail-closed 拒绝所有对冲开仓
            serviceProvider.GetRequiredService<MarketAssistant.Services.Trading.HedgeConfirmationService>();

            // 激活对冲持有监控：启动周期循环（收敛中断的中间态、对账、资金费记账、建议退出）；
            // 没有对冲组时每轮只读一次库，不发任何交易所请求
            serviceProvider.GetRequiredService<MarketAssistant.Services.Trading.Hedge.HedgeMonitor>();

            // 激活指标类告警评估器：同样依赖显式解析启动周期评估循环
            serviceProvider.GetRequiredService<MarketAssistant.Applications.PriceAlert.IndicatorAlertEvaluator>();

            // 激活 AI 评级变化告警：订阅报告归档事件（ReportSaved）
            serviceProvider.GetRequiredService<MarketAssistant.Applications.Analysis.AnalysisRatingAlertService>();

            // 激活套利雷达：启动周期扫描循环；雷达默认关闭，未开启时循环只读设置、不发请求
            serviceProvider.GetRequiredService<MarketAssistant.Applications.Arbitrage.ArbitrageRadarService>();

            // 激活全部已配置环境的交易运行时：每个运行时里的限价单超时管理在构造时启动，周期扫描超时未成交的限价单并撤单；
            // 不在启动时创建，就要等用户打开策略运行页才会开始管理该环境的在途订单
            serviceProvider.GetRequiredService<MarketAssistant.Services.Trading.TradingRuntimes>().GetConfiguredRuntimes();

            // 清理超过保留期的分析师产物；放在最后，清理失败也不会影响上面的服务激活
            var prunedRuns = serviceProvider
                .GetRequiredService<MarketAssistant.Services.Agents.MarketAnalysis.Artifacts.FileAnalystArtifactStore>()
                .PruneExpired();
            if (prunedRuns > 0)
                Log.Information("已清理 {Count} 个超过保留期的分析师产物目录", prunedRuns);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "后台服务激活失败");
        }
    }

    /// <summary>
    /// 初始化价格预警服务并显式观察失败，失败时记录日志并通知用户
    /// </summary>
    private static async Task InitializePriceAlertServiceAsync(PriceAlertService priceAlertService)
    {
        try
        {
            await priceAlertService.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "价格预警服务初始化失败，价格告警功能不可用");
            try
            {
                var notificationService = ServiceProvider?.GetRequiredService<Services.Notification.INotificationService>();
                // NotificationService 内部投递到 UI 线程，后台线程调用安全
                notificationService?.ShowWarning("价格预警服务启动失败，告警功能暂不可用，请重启应用重试");
            }
            catch (Exception notifyEx)
            {
                Log.Error(notifyEx, "价格预警服务初始化失败的通知发送失败");
            }
        }
    }

    /// <summary>
    /// 初始化统一告警中心（建表），失败仅记录日志：告警写入会随首次调用重试
    /// </summary>
    private static async Task InitializeAlertCenterServiceAsync(
        MarketAssistant.Applications.AlertCenter.IAlertCenterService alertCenterService)
    {
        try
        {
            await alertCenterService.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "统一告警中心初始化失败");
        }
    }

    private void OnApplicationExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        try
        {
            GlobalExceptionHandler.Cleanup();

            // 释放根 DI 容器：触发容器创建的全部 IDisposable 单例的释放
            // （ChatClientFactory 缓存的 IChatClient、限流器、SQLite 服务等）。
            // 必须在关闭日志之前执行，保证释放过程中仍可写日志。
            (ServiceProvider as IDisposable)?.Dispose();
            ServiceProvider = null;

            Log.CloseAndFlush();
        }
        catch (Exception ex)
        {
            // 尽最大努力记录退出时的错误
            Console.Error.WriteLine($"应用退出清理时发生错误: {ex}");
        }
    }

    /// <summary>
    /// 托盘图标点击事件（双击或单击）
    /// </summary>
    private void TrayIcon_Clicked(object? sender, EventArgs e)
    {
        ShowMainWindow();
    }

    private void ShowMainWindow_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
    }

    private void Exit_Click(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow != null)
        {
            _mainWindow.Show();
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
    }
}