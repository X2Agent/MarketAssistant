using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

internal sealed class OrderLedgerFixture : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"order-ledger-{Guid.NewGuid():N}.db");
    internal PositionRepository Positions { get; }
    internal DailyStatsRepository DailyStats { get; }
    internal TradeRecordRepository Records { get; }

    internal OrderLedgerFixture(Mock<TradingDataService> data, bool futures = false)
    {
        var env = new TradingEnvironment(TradingVenue.Binance, futures ? TradingMode.FuturesTestnet : TradingMode.SpotDemo);
        var schema = new TradingSchemaInitializer(NullLogger.Instance, _path);
        Positions = new PositionRepository(schema, env, NullLogger.Instance);
        DailyStats = new DailyStatsRepository(schema, env, NullLogger.Instance);
        Records = new TradeRecordRepository(schema, env, NullLogger.Instance, Positions, DailyStats);
        data.Setup(d => d.GetUnsettledTradeRecordsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).Returns(Records.GetUnsettledTradeRecordsAsync);
        data.Setup(d => d.SaveTradeRecordAsync(It.IsAny<TradeRecord>(), It.IsAny<CancellationToken>())).Returns(Records.SaveTradeRecordAsync);
        data.Setup(d => d.ReconcileTradeRecordAsync(It.IsAny<TradeRecord>(), It.IsAny<ExchangeOrderResult>(), It.IsAny<CancellationToken>())).Returns(Records.ReconcileTradeRecordAsync);
    }

    /// <summary>保存一条待成交记录；<paramref name="age"/> 用于构造“已挂起多久”。</summary>
    internal async Task<TradeRecord> SavePendingRecordAsync(
        string symbol = "BTCUSDT",
        long exchangeOrderId = 1001,
        string strategyId = "manual",
        OrderType orderType = OrderType.Limit,
        OrderSide side = OrderSide.Buy,
        TimeSpan? age = null)
    {
        var record = new TradeRecord
        {
            StrategyId = strategyId,
            Symbol = symbol,
            Side = side,
            OrderType = orderType,
            RequestedQty = 1m,
            RequestedPrice = 100m,
            ExchangeOrderId = exchangeOrderId,
            Status = TradeRecordStatus.Pending,
            CreatedAt = DateTime.UtcNow - (age ?? TimeSpan.Zero)
        };
        await Records.SaveTradeRecordAsync(record);
        return record;
    }

    public void Dispose()
    {
        using var conn = new SqliteConnection($"Data Source={_path}");
        SqliteConnection.ClearPool(conn);
        File.Delete(_path);
    }
}
