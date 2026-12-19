using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 特征化测试共用：以最小代价拼出 <see cref="TradingVenueRuntime"/> 与 <see cref="TradingRuntimes"/>。
/// 运行时的成员全是 required 的具体类型，测试只传自己用到的成员，其余留空（调用到会立刻 NRE，暴露多余依赖）。
/// </summary>
internal static class TradingRuntimeTestKit
{
    /// <summary>不关心具体环境的测试用的环境（Binance 现货 Demo）。</summary>
    internal static readonly TradingEnvironment TestEnvironment = new(TradingVenue.Binance, TradingMode.SpotDemo);

    internal static TradingVenueRuntime CreateRuntime(
        TradingEnvironment environment,
        IExchangeClient? exchangeClient = null,
        TradingDataService? dataService = null,
        TradingStrategyService? strategies = null,
        CryptoPortfolioService? portfolio = null,
        TradeExecutor? executor = null,
        MarketMonitor? monitor = null,
        ExchangeConditionOrderService? conditionOrders = null,
        RiskAlertEvaluator? riskAlerts = null,
        OrderStateSyncService? orderSync = null,
        StrategyPerformanceService? performance = null,
        LiquidationRiskEvaluator? liquidation = null) => new()
        {
            Environment = environment,
            ExchangeClient = exchangeClient!,
            DataService = dataService!,
            Strategies = strategies!,
            Portfolio = portfolio!,
            RiskManager = null!,
            Executor = executor!,
            Performance = performance!,
            OrderSync = orderSync!,
            ConditionOrders = conditionOrders!,
            Liquidation = liquidation!,
            RiskAlerts = riskAlerts!,
            Monitor = monitor!,
            PendingOrderTimeout = null!
        };

    /// <summary>没有任何环境的 TradingRuntimes，只用于演练确认事件的中继（执行器 → RequestConfirmationAsync → 订阅方）。</summary>
    internal sealed class RelayOnlyRuntimes : TradingRuntimes;

    /// <summary>用内存里的假停机存储构造全局停机状态；<paramref name="halted"/> 为起始状态。</summary>
    internal static TradingHaltState CreateHaltState(bool halted = false, string reason = "")
    {
        var store = new Mock<ITradingHaltStore>();
        store.Setup(s => s.LoadAsync(It.IsAny<CancellationToken>())).ReturnsAsync((halted, reason, (DateTime?)null));
        store.Setup(s => s.HaltAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        store.Setup(s => s.ResumeAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return new TradingHaltState(store.Object, NullLogger<TradingHaltState>.Instance);
    }

    /// <summary>
    /// 以给定运行时构造一个 TradingRuntimes：已配置环境即这些运行时的环境。
    /// CallBase 保证 <c>GetConfiguredRuntimes</c> 等非虚方法照常工作。
    /// </summary>
    internal static Mock<TradingRuntimes> CreateRuntimes(params TradingVenueRuntime[] runtimes)
    {
        var mock = new Mock<TradingRuntimes> { CallBase = true };
        mock.SetupGet(r => r.ConfiguredEnvironments).Returns([.. runtimes.Select(runtime => runtime.Environment)]);
        mock.Setup(r => r.GetRuntime(It.IsAny<TradingEnvironment>()))
            .Returns<TradingEnvironment>(environment => runtimes.Single(runtime => runtime.Environment == environment));
        return mock;
    }
}
