using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Market;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 按交易环境（场所 × 模式）持有并行运行的 <see cref="TradingVenueRuntime"/>。
/// </summary>
/// <remarks>
/// <para>每个环境的整张对象图（客户端、数据服务、风控、执行器、监控器…）在首次使用时创建，之后常驻；
/// 创建过程不访问网络也不读取凭证（凭证在每次调用时才读），所以创建不会触碰系统钥匙串。</para>
/// <para>"已配置环境"由各场所的工厂判定（<see cref="IExchangeClientFactory.IsConfigured"/>）。
/// 新增场所只需注册它的工厂，这里不用改。</para>
/// <para>停机标记（<see cref="TradingHaltState"/>）、告警与分析报告缓存是全局的，由各运行时共享。</para>
/// </remarks>
public class TradingRuntimes : IDisposable
{
    private readonly IReadOnlyDictionary<TradingVenue, IExchangeClientFactory> _factories;
    private readonly IReadOnlyDictionary<TradingEnvironment, IExchangeClient> _exchangeClients;
    private readonly Dictionary<TradingEnvironment, Lazy<TradingVenueRuntime>> _runtimes = [];
    private readonly TradingSchemaInitializer _schema;
    private readonly TradingHaltState _haltState;
    private readonly IMemoryCache _memoryCache;
    private readonly BinanceMarketDataService _marketDataService;
    private readonly IEnumerable<IVenueDerivativesSource> _derivativesSources;
    private readonly ITradingAgentFactory _agentFactory;
    private readonly AnalysisReportCache _reportCache;
    private readonly SignalAlertEvaluator _signalAlertEvaluator;
    private readonly IAlertCenterService _alertCenterService;
    private readonly IAlertGate _alertGate;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// 任一环境的执行器需要人工确认时触发（订单所属环境随请求携带）。
    /// 无订阅者时视为拒绝：宁可不下单，也不绕过人工确认。
    /// </summary>
    public event Func<TradeConfirmationRequest, Task<bool>>? ConfirmationRequested;

    /// <summary>供单元测试派生/Mock 使用。</summary>
    protected TradingRuntimes()
    {
        _factories = null!;
        _exchangeClients = null!;
        _schema = null!;
        _haltState = null!;
        _memoryCache = null!;
        _marketDataService = null!;
        _derivativesSources = null!;
        _agentFactory = null!;
        _reportCache = null!;
        _signalAlertEvaluator = null!;
        _alertCenterService = null!;
        _alertGate = null!;
        _loggerFactory = null!;
        SupportedEnvironments = [];
    }

    /// <param name="exchangeClients">
    /// 每个环境的原始客户端（全应用共享，签名器有状态不能建两套）；
    /// 资产总览读余额也用这批实例，只有交易运行时会再加一层健康度埋点。
    /// </param>
    public TradingRuntimes(
        IEnumerable<IExchangeClientFactory> factories,
        IReadOnlyDictionary<TradingEnvironment, IExchangeClient> exchangeClients,
        TradingSchemaInitializer schema,
        TradingHaltState haltState,
        IMemoryCache memoryCache,
        BinanceMarketDataService marketDataService,
        IEnumerable<IVenueDerivativesSource> derivativesSources,
        ITradingAgentFactory agentFactory,
        AnalysisReportCache reportCache,
        SignalAlertEvaluator signalAlertEvaluator,
        IAlertCenterService alertCenterService,
        IAlertGate alertGate,
        ILoggerFactory loggerFactory)
    {
        _factories = factories.ToDictionary(factory => factory.Venue);
        _exchangeClients = exchangeClients;
        _schema = schema;
        _haltState = haltState;
        _memoryCache = memoryCache;
        _marketDataService = marketDataService;
        _derivativesSources = derivativesSources;
        _agentFactory = agentFactory;
        _reportCache = reportCache;
        _signalAlertEvaluator = signalAlertEvaluator;
        _alertCenterService = alertCenterService;
        _alertGate = alertGate;
        _loggerFactory = loggerFactory;

        SupportedEnvironments =
        [
            .. _factories.Values.SelectMany(factory =>
                factory.SupportedModes.Select(mode => new TradingEnvironment(factory.Venue, mode)))
        ];
        foreach (var environment in SupportedEnvironments)
            _runtimes[environment] = new Lazy<TradingVenueRuntime>(() => CreateRuntime(environment));
    }

    /// <summary>应用支持的全部环境（各场所工厂声明的模式汇总），按场所注册顺序排列。</summary>
    public IReadOnlyList<TradingEnvironment> SupportedEnvironments { get; }

    /// <summary>已配置凭证的环境：只有这些环境能真正交易，策略与持仓也只在这些环境里展示。</summary>
    public virtual IReadOnlyList<TradingEnvironment> ConfiguredEnvironments =>
        [.. SupportedEnvironments.Where(IsEnvironmentConfigured)];

    /// <summary>每次操作时读取凭证工厂的当前状态，避免已打开页面缓存补配密钥前的结果。</summary>
    public bool IsEnvironmentConfigured(TradingEnvironment environment) =>
        _factories[environment.Venue].IsConfigured(environment.Mode);

    /// <summary>取某个环境的运行时（首次调用时创建）。</summary>
    /// <exception cref="KeyNotFoundException">该环境不在 <see cref="SupportedEnvironments"/> 内。</exception>
    public virtual TradingVenueRuntime GetRuntime(TradingEnvironment environment) => _runtimes[environment].Value;

    /// <summary>已配置环境的运行时（逐个创建）。紧急停止、应用启动都以此遍历。</summary>
    public IReadOnlyList<TradingVenueRuntime> GetConfiguredRuntimes() =>
        [.. ConfiguredEnvironments.Select(GetRuntime)];

    private TradingVenueRuntime CreateRuntime(TradingEnvironment environment)
    {
        var factory = _factories[environment.Venue];
        var rawClient = _exchangeClients[environment];

        var apiHealthMonitor = new ApiHealthMonitor();
        IExchangeClient client = new HealthTrackingExchangeClient(rawClient, apiHealthMonitor);
        var dataService = new TradingDataService(
            environment, _schema, _loggerFactory.CreateLogger<TradingDataService>());
        var strategies = new TradingStrategyService(dataService);
        var portfolio = new CryptoPortfolioService(
            client, _marketDataService, dataService, _memoryCache,
            _loggerFactory.CreateLogger<CryptoPortfolioService>());
        var shadow = new ShadowTradingService(dataService, _loggerFactory.CreateLogger<ShadowTradingService>());
        var performance = new StrategyPerformanceService(dataService, shadow);
        var riskManager = new RiskManager(
            dataService, portfolio, client, _haltState, apiHealthMonitor,
            _loggerFactory.CreateLogger<RiskManager>(), _derivativesSources, performance);
        var executor = new TradeExecutor(
            client, riskManager, dataService, _loggerFactory.CreateLogger<TradeExecutor>(),
            _alertGate, _alertCenterService);
        executor.ConfirmationRequested += RequestConfirmationAsync;

        var orderSync = new OrderStateSyncService(
            client, dataService, portfolio, _alertCenterService,
            _loggerFactory.CreateLogger<OrderStateSyncService>());
        var reconciliation = new PositionReconciliationService(
            client, dataService, executor, _alertCenterService,
            _loggerFactory.CreateLogger<PositionReconciliationService>());
        var conditionOrders = new ExchangeConditionOrderService(
            strategies, executor, dataService, client,
            _loggerFactory.CreateLogger<ExchangeConditionOrderService>());
        var liquidation = new LiquidationRiskEvaluator(
            client, dataService, _alertCenterService, _loggerFactory.CreateLogger<LiquidationRiskEvaluator>());
        var riskAlerts = new RiskAlertEvaluator(
            _alertCenterService, dataService, portfolio, liquidation,
            _loggerFactory.CreateLogger<RiskAlertEvaluator>());
        var aiExecutor = new AISignalStrategyExecutor(
            _agentFactory, dataService, strategies, portfolio, _reportCache, executor, shadow,
            _signalAlertEvaluator,
            new CryptoTradingExecutionTools(
                portfolio, client, _loggerFactory.CreateLogger<CryptoTradingExecutionTools>()),
            new CryptoStrategyTools(strategies, dataService, _loggerFactory.CreateLogger<CryptoStrategyTools>()),
            _loggerFactory.CreateLogger<AISignalStrategyExecutor>());
        var strategyEngine = new StrategyEngine(
            dataService, strategies, _loggerFactory.CreateLogger<StrategyEngine>());

        var orderUpdates = factory.CreateOrderUpdateStream(environment.Mode);
        var monitor = new MarketMonitor(
            factory.CreatePriceFeed(environment.Mode), strategyEngine, executor, aiExecutor, orderSync,
            conditionOrders, strategies, dataService, orderUpdates, rawClient as IExchangeReadiness,
            riskAlerts, _signalAlertEvaluator, _haltState, reconciliation,
            _loggerFactory.CreateLogger<MarketMonitor>());

        // 限价单超时撤单在构造时自启动周期扫描：与监控器是否开启无关，挂在交易所的限价单都要按时撤
        var pendingOrderTimeout = new PendingOrderTimeoutService(
            client, dataService, _alertCenterService,
            _loggerFactory.CreateLogger<PendingOrderTimeoutService>());

        return new TradingVenueRuntime
        {
            Environment = environment,
            ExchangeClient = client,
            DataService = dataService,
            Strategies = strategies,
            Portfolio = portfolio,
            RiskManager = riskManager,
            Executor = executor,
            Performance = performance,
            OrderSync = orderSync,
            ConditionOrders = conditionOrders,
            Liquidation = liquidation,
            RiskAlerts = riskAlerts,
            Monitor = monitor,
            PendingOrderTimeout = pendingOrderTimeout,
            OrderUpdates = orderUpdates,
            InstrumentRules = rawClient as IInstrumentRules,
            FundingIncome = rawClient as IFundingIncomeSource
        };
    }

    /// <summary>各环境执行器的确认请求统一经此转给 <see cref="ConfirmationRequested"/>；无订阅者时拒绝。</summary>
    public Task<bool> RequestConfirmationAsync(TradeConfirmationRequest request) =>
        ConfirmationRequested?.Invoke(request) ?? Task.FromResult(false);

    public void Dispose()
    {
        foreach (var runtime in _runtimes.Values.Where(lazy => lazy.IsValueCreated).Select(lazy => lazy.Value))
        {
            runtime.Executor.ConfirmationRequested -= RequestConfirmationAsync;
            runtime.Dispose();
        }
    }
}
