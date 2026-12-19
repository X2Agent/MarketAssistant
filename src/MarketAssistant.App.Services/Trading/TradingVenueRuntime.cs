using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 单个交易环境（场所 × 模式）的完整运行时对象图：客户端、数据服务、风控、执行器、监控器等
/// 在构造时就绑定同一个固定环境，彼此只引用本环境的实例。
/// </summary>
/// <remarks>
/// 不同环境的运行时互相独立、可同时运行（如币安实盘合约与 OKX 模拟合约并行），
/// 订单、策略、持仓与成交记录按环境隔离，不存在"运行中切换环境"这类状态。
/// 由 <see cref="TradingRuntimes"/> 创建与持有，调用方不要自行构造。
/// </remarks>
public sealed class TradingVenueRuntime : IDisposable
{
    public required TradingEnvironment Environment { get; init; }

    /// <summary>本环境的交易所客户端（已加 API 健康度埋点）。</summary>
    public required IExchangeClient ExchangeClient { get; init; }

    public required TradingDataService DataService { get; init; }

    public required TradingStrategyService Strategies { get; init; }

    public required CryptoPortfolioService Portfolio { get; init; }

    public required RiskManager RiskManager { get; init; }

    public required TradeExecutor Executor { get; init; }

    public required StrategyPerformanceService Performance { get; init; }

    public required OrderStateSyncService OrderSync { get; init; }

    public required ExchangeConditionOrderService ConditionOrders { get; init; }

    public required LiquidationRiskEvaluator Liquidation { get; init; }

    public required RiskAlertEvaluator RiskAlerts { get; init; }

    public required MarketMonitor Monitor { get; init; }

    public required PendingOrderTimeoutService PendingOrderTimeout { get; init; }

    /// <summary>订单推送流；场所没有此能力时为 null，靠监控器的周期对账兜底。</summary>
    public IOrderUpdateStream? OrderUpdates { get; init; }

    /// <summary>下单规则查询；场所没有此能力时为 null，对冲预检据此拒绝（没有规则就不能对齐两条腿的数量）。</summary>
    public IInstrumentRules? InstrumentRules { get; init; }

    /// <summary>资金费流水查询；场所没有此能力（或是现货环境）时为 null，对冲组的净盈亏不含这条腿的资金费。</summary>
    public IFundingIncomeSource? FundingIncome { get; init; }

    /// <summary>释放本环境持有的后台资源（价格流由所属场所的工厂释放）。</summary>
    public void Dispose()
    {
        Monitor.Dispose();
        PendingOrderTimeout.Dispose();
        Executor.Dispose();
        (OrderUpdates as IDisposable)?.Dispose();
    }
}
