using System.Text.Json;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 策略冷却端到端：评估间隔读的是从数据库读回的 <see cref="TradingStrategy.LastTriggeredAt"/>，
/// 所以要经真实仓储走一遍“写入 → 读回 → 引擎判断”。
/// 内存里直接赋值 <c>LastTriggeredAt</c> 的用例（见 <c>StrategyEngineTriggerTest</c>）测不到读回时的时区问题。
/// </summary>
[TestClass]
public sealed class StrategyCooldownPersistenceTest
{
    private const string Symbol = "BTCUSDT";

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(120, 60, true, DisplayName = "距上次评估 120 秒、间隔 60 秒 → 触发")]
    [DataRow(10, 3600, false, DisplayName = "距上次评估 10 秒、间隔 1 小时 → 不触发")]
    public async Task AISignal_PersistedLastTriggeredAt_ShouldGateByRealElapsedTime(
        int secondsSinceLastEvaluation, int intervalSeconds, bool expectEvaluation)
    {
        using var directory = new TemporaryDirectory();
        var environment = new TradingEnvironment(TradingVenue.Binance, TradingMode.SpotDemo);
        var schema = new TradingSchemaInitializer(NullLogger.Instance, Path.Combine(directory.Path, "trading.db"));
        var repository = new TradingStrategyRepository(schema, environment, NullLogger.Instance);
        await repository.SaveStrategyAsync(new TradingStrategy
        {
            Id = "ai-1",
            Symbol = Symbol,
            Type = StrategyType.AISignal,
            Side = OrderSide.Buy,
            Status = StrategyStatus.Active,
            Quantity = 1m,
            CustomParams = JsonSerializer.Serialize(new AISignalParams { AnalysisIntervalSeconds = intervalSeconds }),
            LastTriggeredAt = DateTime.UtcNow.AddSeconds(-secondsSinceLastEvaluation)
        });

        var data = new Mock<TradingDataService>(environment, NullLogger<TradingDataService>.Instance);
        data.Setup(d => d.UpdateStrategyLastTriggeredAtAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(repository.UpdateStrategyLastTriggeredAtAsync);
        var strategies = new Mock<TradingStrategyService>(data.Object);
        strategies.Setup(s => s.GetStrategiesByStatusAsync(StrategyStatus.Active, It.IsAny<CancellationToken>()))
            .Returns(repository.GetStrategiesByStatusAsync);
        var engine = new StrategyEngine(data.Object, strategies.Object, NullLogger<StrategyEngine>.Instance);

        var triggered = await engine.EvaluateAndUpdateStrategiesAsync(Symbol, 100m);

        Assert.AreEqual(expectEvaluation, triggered.Count == 1,
            "冷却按真实经过时间判断；读回时区错位会让 UTC+ 时区长时间不触发、UTC− 时区重复触发");
    }
}
