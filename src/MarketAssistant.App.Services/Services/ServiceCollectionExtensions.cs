using MarketAssistant.Agents.ContextProviders;
using MarketAssistant.Agents.Middleware;
using MarketAssistant.Agents.PromptConfiguration;
using MarketAssistant.Agents.TokenManagement;
using MarketAssistant.Agents.InvestmentSelection;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.AlertCenter.Channels;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Briefing;
using MarketAssistant.Agents.InvestmentSelection.Executors;
using MarketAssistant.Agents.MarketAnalysis;
using MarketAssistant.Agents.Tools;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.InvestmentSelection;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Rag.Extensions;
using MarketAssistant.Services.Archive;
using MarketAssistant.Services.Cache;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Rag.Interfaces;
using MarketAssistant.Rag.Services;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Mcp;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Serilog;

namespace MarketAssistant.Services;

/// <summary>
/// App.Services 业务服务注册扩展（非 UI 层）
/// </summary>
public static partial class BusinessServiceCollectionExtensions
{
    /// <summary>
    /// 注册所有业务服务（不含 UI/Avalonia 特定服务）
    /// </summary>
    public static IServiceCollection AddBusinessServices(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddNamedMarketHttpClients();
        services.AddAShareDataProviders();
        services.AddWeb3DataProviders();
        services.AddAgentTools();
        services.AddAgentInfrastructure();
        services.AddRagServices();
        services.AddMarketDataServices();
        services.AddTradingServices();
        services.AddWorkflowServices();
        services.AddMarketModules();
        services.AddSingleton<GitHubReleaseService>();
        services.AddSingleton(new Agents.MarketAnalysis.Artifacts.FileAnalystArtifactStore(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                AppInfo.AppName,
                "analyst-artifacts")));
        services.AddSingleton<Agents.MarketAnalysis.Artifacts.IAnalystArtifactStore>(
            provider => provider.GetRequiredService<Agents.MarketAnalysis.Artifacts.FileAnalystArtifactStore>());
        return services;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Agent Tools — Keyed Services（A股 + 虚拟币）
    // ─────────────────────────────────────────────────────────────────────────

    private static IServiceCollection AddAgentTools(this IServiceCollection services)
    {
        services.AddSingleton<IUserSettingService, UserSettingService>();
        services.AddSingleton<MarketContext>();

        // 通用工具
        services.AddSingleton<GroundingSearchTools>();
        services.AddSingleton<MemoryManagementTools>();
        services.AddSingleton<SessionSearchTools>();
        services.AddSingleton<KnowledgeGraphTools>();

        return services;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Agent 基础设施（工厂 / MAF / MCP / 向量存储）
    // ─────────────────────────────────────────────────────────────────────────

    private static IServiceCollection AddAgentInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<IEmbeddingFactory, EmbeddingFactory>();
        services.AddSingleton<IModelDiscoveryService, ModelDiscoveryService>();
        services.AddSingleton<Infrastructure.Providers.DocumentVectorizationService>();
        services.AddSingleton<IWebSearchService, WebSearchService>();
        services.AddSingleton<IChatClientFactory, ChatClientFactory>();
        services.AddSingleton<IImageCaptionClientFactory, ImageCaptionClientFactory>();
        services.AddSingleton<IAnalystAgentFactory, AnalystAgentFactory>();
        services.AddSingleton<AnalystPromptLoader>();

        // MAF 中间件与会话级 Context Provider 工厂
        services.AddSingleton<ITokenUsageRecorder, TokenUsageRecorder>();
        services.AddSingleton<TokenTrackingMiddleware>();
        services.AddSingleton<ConversationCompactionProviderFactory>();

        services.AddSingleton(sp =>
            // 审批全部关闭的安全前提：skills 目录位于应用安装目录（AppContext.BaseDirectory/skills），
            // 内容随构建分发，普通用户对安装目录通常无写权限，故免审批自动加载/读取/执行可接受。
            // 若未来支持用户可写位置的自定义 skill 目录，必须恢复对应审批开关，否则存在
            // skill 内容被替换后脚本被自动执行的攻击面。
            new AgentSkillsProvider(
                skillPath: Path.Combine(AppContext.BaseDirectory, "skills"),
                options: new AgentSkillsProviderOptions
                {
                    DisableLoadSkillApproval = true,
                    DisableReadSkillResourceApproval = true,
                    DisableRunSkillScriptApproval = true
                }));

        services.AddSingleton<MCPServerConfigService>();
        services.AddSingleton<McpToolAuditLogger>();
        services.AddSingleton<McpService>();
        services.AddSingleton<McpToolContextProvider>();

        // AI Context Providers（Memory / RAG）
        services.AddSingleton<UserMemoryService>();
        services.AddSingleton<LayeredMemoryContextProvider>();
        services.AddSingleton<UserKnowledgeGraphService>();
        services.AddSingleton<MemoryExtractionService>();
        services.AddSingleton<ChatSessionPersistenceService>();
        services.AddSingleton<IMarketChatSessionFactory, MarketChatSessionFactory>();

        var store = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppInfo.AppName,
            "vector.sqlite");
        services.AddSqliteVectorStore(_ => $"Data Source={store}");

        // P1-01：文档段落清单（与向量库同目录的旁路 SQLite）
        var catalogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppInfo.AppName,
            "rag-catalog.sqlite");
        services.AddSingleton<IRagDocumentCatalog>(_ => new SqliteRagDocumentCatalog(catalogPath));

        return services;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 市场行情 / 数据 API 服务
    // ─────────────────────────────────────────────────────────────────────────

    private static IServiceCollection AddMarketDataServices(this IServiceCollection services)
    {
        services.AddSingleton<CoinGeckoApiService>();
        services.AddSingleton<ICryptoAliasRegistry, CryptoAliasRegistry>();
        services.AddSingleton<BinanceMarketDataService>();
        services.AddSingleton<BinanceWebSocketService>();
        services.AddSingleton<AlternativeMeClient>();

        // 链上代币（DEX）行情：搜索 / 批量行情 / K 线，资产页、自选、价格告警与 AI 分析共用
        services.AddSingleton<ChainTokenMarketService>();

        // 资产总览：监控地址 / 交易所只读两类来源读成一个统一估值快照
        services.AddSingleton<PortfolioStore>();
        services.AddSingleton<FxRateService>();
        services.AddSingleton<WatchAddressBalanceReader>();
        services.AddSingleton<PortfolioValuer>();
        services.AddSingleton<PortfolioService>();

        // 跨场所永续合约汇总：每个场所一个 IVenueDerivativesSource（注册顺序即展示顺序），情绪工具与套利雷达共用；
        // 新增场所在此加一行，聚合器与雷达不用改
        services.AddSingleton<OkxClient>();
        services.AddSingleton<HyperliquidClient>();
        services.AddSingleton<IVenueDerivativesSource, BinanceDerivativesSource>();
        services.AddSingleton<IVenueDerivativesSource, OkxDerivativesSource>();
        services.AddSingleton<IVenueDerivativesSource, HyperliquidDerivativesSource>();
        services.AddSingleton<CryptoDerivativesAggregator>();
        services.AddSingleton<ISettledFundingSource>(sp => sp.GetRequiredService<CryptoDerivativesAggregator>());

        // 统一告警中心：AlertGate 单实例（AlertCenterService 与 TradeExecutor 共享）
        services.AddSingleton<AlertGate>();
        services.AddSingleton<IAlertGate>(sp => sp.GetRequiredService<AlertGate>());
        services.AddSingleton<IAlertCenterService, AlertCenterService>();

        // 告警触达通道：桌面通知之外的进程外出口（飞书自定义机器人）
        services.AddSingleton<FeishuWebhookClient>();
        services.AddSingleton<IAlertChannel, FeishuAlertChannel>();

        services.AddSingleton<PriceAlertService>();
        // 自选股批量规则符号解析与指标类规则周期评估（指标规则不走价格 tick 路径）
        services.AddSingleton<AlertRuleSymbolResolver>();
        services.AddSingleton<IndicatorAlertEvaluator>();
        // AI 评级变化告警：订阅报告归档事件，显式解析激活
        services.AddSingleton<AnalysisRatingAlertService>();
        // 只读套利雷达：默认关闭，用户在雷达页开启后才产生后台请求；服务同样需要显式解析激活
        services.AddSingleton<IArbitrageRadarScanner, ArbitrageRadarScanner>();
        // 雷达机会战绩：满足告警条件的资金费类机会记入 radar_opportunities，7 天后用已结算资金费核对预期（只读）
        services.AddSingleton<RadarRecordService>();
        services.AddSingleton<ArbitrageRadarService>();
        services.AddSingleton<ReportArchiveService>();
        // 战绩：把归档的实时信号放到日 K 上检验，并只读展示 AI 策略的影子战绩与实盘准入预检
        services.AddSingleton<TrackRecordService>();
        services.AddSingleton<IAnalysisCacheService, AnalysisCacheService>();

        // 每日 AI 简报：按市场 Keyed 注册（各自的市场自选/要闻数据源）
        services.AddKeyedSingleton<IDailyBriefingService, DailyBriefingService>(MarketType.AShare);
        services.AddKeyedSingleton<IDailyBriefingService, DailyBriefingService>(MarketType.Crypto);

        return services;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 自主交易模块
    // ─────────────────────────────────────────────────────────────────────────

    private static IServiceCollection AddTradingServices(this IServiceCollection services)
    {
        services.AddSingleton<ITradingCredentialStore, TradingCredentialStore>();
        services.AddSingleton<AnalysisReportCache>();
        // 本地交易库的建表与迁移全进程只做一次：各环境的仓储共用同一个初始化器，避免并发迁移互相抢写锁
        services.AddSingleton(sp => new TradingSchemaInitializer(
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<TradingSchemaInitializer>()));
        // 默认环境只表达"用户当前关注哪个环境"（页面筛选与新建默认值），不决定订单发往哪里
        services.AddSingleton<TradingEnvironmentService>();
        // 交易所客户端由工厂按「场所 × 模式」构建，组合根不感知具体交易所实现（P1-5）。
        // 每个场所一个工厂、各自声明支持的模式，汇总成完整的环境字典；
        // 不支持的组合不注册，访问到会明确抛错（而不是拿到一个错场所的客户端）。
        services.AddSingleton<BinanceExchangeClientFactory>();
        services.AddSingleton<IExchangeClientFactory>(sp => sp.GetRequiredService<BinanceExchangeClientFactory>());
        services.AddSingleton<OkxExchangeClientFactory>();
        services.AddSingleton<IExchangeClientFactory>(sp => sp.GetRequiredService<OkxExchangeClientFactory>());
        // Hyperliquid 永续（主网 + 测试网）：Agent 钱包凭证单独存放，工厂构造客户端时不读凭证
        services.AddSingleton<IHyperliquidCredentialStore, HyperliquidCredentialStore>();
        services.AddSingleton(sp => new HyperliquidExchangeClientFactory(
            sp.GetRequiredService<IHyperliquidCredentialStore>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<TradingSchemaInitializer>().OpenInitializedConnectionAsync,
            sp.GetRequiredService<BinanceMarketDataService>()));
        services.AddSingleton<IExchangeClientFactory>(sp => sp.GetRequiredService<HyperliquidExchangeClientFactory>());

        // 完整的「环境 → 原始客户端」字典单独注册：交易运行时在它外面加健康度埋点，
        // 资产总览要遍历所有已配置的实盘环境，两边必须共享同一批客户端实例（签名器有状态，不能建两套）。
        services.AddSingleton<IReadOnlyDictionary<TradingEnvironment, IExchangeClient>>(sp =>
        {
            var clients = new Dictionary<TradingEnvironment, IExchangeClient>();
            foreach (var factory in sp.GetServices<IExchangeClientFactory>())
            {
                foreach (var mode in factory.SupportedModes)
                    clients[new TradingEnvironment(factory.Venue, mode)] = factory.Create(mode);
            }

            return clients;
        });

        // 交易紧急停止状态：全局闸门（覆盖所有环境），风控与监控启动共用（内存态 + 持久化）
        services.AddSingleton<ITradingHaltStore>(sp => new TradingControlRepository(
            sp.GetRequiredService<TradingSchemaInitializer>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<TradingControlRepository>()));
        services.AddSingleton<TradingHaltState>();
        // 每个交易环境一张完整的运行时对象图（客户端、风控、执行器、监控器…），首次使用时创建、各环境并行运行
        services.AddSingleton<TradingRuntimes>();
        services.AddSingleton<HedgeGroupService>();
        services.AddSingleton<HedgeMonitor>();
        services.AddSingleton<HedgePlanner>();
        // 雷达扫描器只认这个窄接口：由已配置环境推导「哪些场所可对冲」，扫描器不依赖交易模块
        services.AddSingleton<IHedgeScopeProvider>(sp => sp.GetRequiredService<HedgePlanner>());
        services.AddSingleton<EmergencyStopService>();
        services.AddSingleton<SignalAlertEvaluator>();
        services.AddSingleton<ITradingAgentFactory, TradingAgentFactory>();

        return services;
    }
    // ─────────────────────────────────────────────────────────────────────────
    // 工作流服务（投资选择 + 市场分析）
    // ─────────────────────────────────────────────────────────────────────────

    private static IServiceCollection AddWorkflowServices(this IServiceCollection services)
    {
        // 投资选择工作流；Executor 为 Transient，由工作流在每次 Run 内重新解析，
        // 避免 Singleton Executor 在并发分析间共享可变状态和模型引用。
        services.AddTransient<ScreenInvestmentTargetsExecutor>();
        services.AddTransient<AnalyzeAssetsExecutor>();
        services.AddSingleton<InvestmentSelectionWorkflow>();
        services.AddSingleton<InvestmentSelectionService>();

        // 市场分析工作流；Executor 在每次 Run 内创建，避免共享可变状态和模型固化。
        services.AddSingleton<MarketAnalysisWorkflow>();
        services.AddSingleton<AnalysisOrchestrationService>();
        // 预测市场专用单次 AI 决策分析（不进入多分析师工作流）；结论由 PredictionRecordService 记录并在结算后核对
        services.AddSingleton<PredictionAnalysisService>();
        services.AddSingleton<PredictionRecordService>();

        return services;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 市场模块——每个市场一个模块类，新增市场只需实现 IMarketModule 并加入列表
    // ─────────────────────────────────────────────────────────────────────────

    private static readonly IMarketModule[] _marketModules =
    [
        new AShareMarketModule(),
        new CryptoMarketModule(),
        new PredictionMarketModule(),
    ];

    private static IServiceCollection AddMarketModules(this IServiceCollection services)
    {
        foreach (var module in _marketModules)
            module.Register(services);
        return services;
    }

    /// <summary>
    /// 配置 Serilog 日志服务
    /// </summary>
    public static ILoggingBuilder ConfigureLogging(this ILoggingBuilder logging, IUserSettingService userSettingService)
    {
        var logPath = userSettingService.CurrentSetting.LogPath;
        try
        {
            Directory.CreateDirectory(logPath);
        }
        catch (Exception ex)
        {
            // 此时 Serilog 尚未配置，只能走 Console；后续 WriteTo.File 也会因目录缺失失败，提前暴露原因
            Console.Error.WriteLine($"创建日志目录失败: {logPath}\n{ex}");
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console()
            .WriteTo.File(Path.Combine(logPath, "log.txt"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 10_000_000,
                retainedFileCountLimit: 7)
            .CreateLogger();

        logging.ClearProviders();
        logging.AddSerilog(Log.Logger);

        logging.SetMinimumLevel(LogLevel.Information);

        return logging;
    }
}
