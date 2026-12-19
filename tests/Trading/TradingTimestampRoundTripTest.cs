using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 交易表时间的 UTC 往返：库里以 ISO 8601（UTC，带 Z）写入，读回必须仍是同一时刻的 UTC。
/// 读成本地时间会让所有“与 <see cref="DateTime.UtcNow"/> 相减”的逻辑偏差一个时区——限价单超时撤单、
/// 部分成交撤余量、AI 信号评估间隔与 DCA 定投间隔都靠这个差值（UTC+8 下曾让 120 秒的挂单超时变成约 8 小时）。
/// 这里用固定时刻断言 Kind 与相等，结果与机器所在时区无关。
/// </summary>
[TestClass]
public sealed class TradingTimestampRoundTripTest
{
    private static readonly DateTime Created = new(2026, 11, 30, 1, 25, 39, 123, DateTimeKind.Utc);
    private static readonly DateTime Completed = Created.AddMinutes(3);

    private static void AssertUtc(DateTime expected, DateTime actual)
    {
        Assert.AreEqual(DateTimeKind.Utc, actual.Kind, "读回必须是 UTC；读成本地时间会让与 UtcNow 的差值偏一个时区");
        Assert.AreEqual(expected, actual);
    }

    private static TradingStrategyRepository CreateStrategyRepository(TemporaryDirectory directory)
    {
        var environment = TradingRuntimeTestKit.TestEnvironment;
        var schema = new TradingSchemaInitializer(NullLogger.Instance, Path.Combine(directory.Path, "trading.db"));
        return new TradingStrategyRepository(schema, environment, NullLogger.Instance);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task TradeRecord_CreatedAtAndCompletedAt_ShouldRoundTripAsUtc()
    {
        using var ledger = new OrderLedgerFixture(new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance));
        await ledger.Records.SaveTradeRecordAsync(new TradeRecord
        {
            Symbol = "BTCUSDT",
            Status = TradeRecordStatus.Filled,
            CreatedAt = Created,
            CompletedAt = Completed
        });

        var read = (await ledger.Records.GetTradeRecordsAsync()).Single();

        AssertUtc(Created, read.CreatedAt);
        AssertUtc(Completed, read.CompletedAt!.Value);
        Assert.AreEqual(
            TimeZoneInfo.ConvertTimeFromUtc(Created, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm:ss"),
            read.LocalTimeText,
            "交易历史页展示的是本地时间，读回改成 UTC 后不能让界面时间变化");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void TradeRecord_LocalTimeText_ShouldConvertUtcToLocalTime()
    {
        var record = new TradeRecord { CreatedAt = Created };

        var expected = TimeZoneInfo.ConvertTimeFromUtc(Created, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm:ss");

        Assert.AreEqual(expected, record.LocalTimeText, "内存里新建的记录 CreatedAt 也是 UTC，展示前同样要转本地");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Position_OpenedAt_ShouldRoundTripAsUtc()
    {
        using var ledger = new OrderLedgerFixture(new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance));
        await ledger.Positions.OpenPositionAsync(new Position
        {
            Symbol = "BTCUSDT",
            Side = PositionSide.Long,
            Quantity = 1m,
            EntryPrice = 100m,
            OpenedAt = Created
        });

        var read = (await ledger.Positions.GetOpenPositionsAsync("BTCUSDT")).Single();

        AssertUtc(Created, read.OpenedAt);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Strategy_CreatedAtAndLastTriggeredAt_ShouldRoundTripAsUtc()
    {
        using var directory = new TemporaryDirectory();
        var repository = CreateStrategyRepository(directory);
        await repository.SaveStrategyAsync(new TradingStrategy
        {
            Id = "s1",
            Symbol = "BTCUSDT",
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Active,
            CreatedAt = Created,
            LastTriggeredAt = Completed
        });

        var read = (await repository.GetStrategyAsync("s1"))!;

        AssertUtc(Created, read.CreatedAt);
        AssertUtc(Completed, read.LastTriggeredAt!.Value);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Strategy_UpdateLastTriggeredAt_ShouldReadBackAsJustNow()
    {
        using var directory = new TemporaryDirectory();
        var repository = CreateStrategyRepository(directory);
        await repository.SaveStrategyAsync(new TradingStrategy
        {
            Id = "s1",
            Symbol = "BTCUSDT",
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Active
        });

        await repository.UpdateStrategyLastTriggeredAtAsync("s1");
        var read = (await repository.GetStrategyAsync("s1"))!;

        var elapsed = DateTime.UtcNow - read.LastTriggeredAt!.Value;
        Assert.IsTrue(elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1),
            $"刚写入的评估时间读回后应约等于现在，实际相差 {elapsed.TotalHours:F2} 小时");
    }
}
