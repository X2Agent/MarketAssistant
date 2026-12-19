using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 交易所订单结果 → 本地账本的归一契约（特征化测试）。
/// 任何交易所适配器（含将来的 Hyperliquid）都必须按这套词汇与字段口径返回订单结果，
/// 否则对账、超时撤单、绩效统计会静默偏差；这里把当前行为固定下来。
/// </summary>
[TestClass]
public sealed class TradeRecordContractTest
{
    private OrderLedgerFixture? _ledger;

    [TestCleanup]
    public void Cleanup() => _ledger?.Dispose();

    private OrderLedgerFixture CreateLedger()
    {
        _ledger = new OrderLedgerFixture(new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance));
        return _ledger;
    }

    private static TradeRecord PendingRecord() => new()
    {
        StrategyId = "s1",
        Symbol = "BTCUSDT",
        Side = OrderSide.Buy,
        OrderType = OrderType.Limit,
        RequestedQty = 1m,
        RequestedPrice = 100m,
        Status = TradeRecordStatus.Pending
    };

    private static ExchangeOrderResult Filled(string orderId, Action<ExchangeOrderResult>? customize = null)
    {
        var result = new ExchangeOrderResult
        {
            OrderId = orderId,
            Status = "FILLED",
            RequestedQty = 1m,
            ExecutedQty = 1m,
            AveragePrice = 100m
        };
        customize?.Invoke(result);
        return result;
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("NEW", TradeRecordStatus.Pending)]
    [DataRow("TRIGGERED", TradeRecordStatus.Pending)]
    [DataRow("PARTIALLY_FILLED", TradeRecordStatus.PartiallyFilled)]
    [DataRow("FILLED", TradeRecordStatus.Filled)]
    [DataRow("CANCELED", TradeRecordStatus.Cancelled)]
    [DataRow("CANCELLED", TradeRecordStatus.Cancelled)]
    [DataRow("REJECTED", TradeRecordStatus.Failed)]
    [DataRow("EXPIRED", TradeRecordStatus.Failed)]
    public async Task StatusVocabulary_ShouldMapToLedgerStatus(string exchangeStatus, TradeRecordStatus expected)
    {
        var ledger = CreateLedger();
        var record = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(record);
        var executedQty = exchangeStatus switch
        {
            "FILLED" => 1m,
            "PARTIALLY_FILLED" => 0.4m,
            _ => 0m
        };

        await ledger.Records.ReconcileTradeRecordAsync(record, new ExchangeOrderResult
        {
            OrderId = "7001",
            Status = exchangeStatus,
            RequestedQty = 1m,
            ExecutedQty = executedQty,
            AveragePrice = 100m
        });

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(expected, persisted.Status, "词汇表之外的状态一律按待成交处理，不会被当作终态");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RejectedOrder_ShouldCompleteRecordAndLeaveUnsettledQueue()
    {
        // TradeExecutor 对明确拒单就是这样回写的：不带订单号，只带 REJECTED
        var ledger = CreateLedger();
        var record = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(record);

        await ledger.Records.ReconcileTradeRecordAsync(record, new ExchangeOrderResult { Status = "REJECTED" });

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.Failed, persisted.Status);
        Assert.IsNotNull(persisted.CompletedAt);
        Assert.AreEqual(0L, persisted.ExchangeOrderId);
        Assert.AreEqual(0, (await ledger.Records.GetUnsettledTradeRecordsAsync()).Count,
            "被拒记录必须离开待同步队列，否则会一直阻塞同一标的的后续下单");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ExchangeOrderId_ShouldBackfillOnlyWhenNumeric()
    {
        var ledger = CreateLedger();
        var numeric = PendingRecord();
        var nonNumeric = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(numeric);
        await ledger.Records.SaveTradeRecordAsync(nonNumeric);

        await ledger.Records.ReconcileTradeRecordAsync(numeric, new ExchangeOrderResult { OrderId = "9009", Status = "NEW", RequestedQty = 1m });
        await ledger.Records.ReconcileTradeRecordAsync(nonNumeric, new ExchangeOrderResult { OrderId = "0xabc", Status = "NEW", RequestedQty = 1m });

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).ToDictionary(r => r.Id);
        Assert.AreEqual(9009L, persisted[numeric.Id].ExchangeOrderId);
        Assert.AreEqual(0L, persisted[nonNumeric.Id].ExchangeOrderId,
            "订单号必须是十进制整数；否则账本里一直是“未知订单号”，同一标的的下单会被冻结等待核对");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ExecutedPrice_ShouldPreferQuoteTotal_ThenAveragePrice_ThenOrderPrice()
    {
        var ledger = CreateLedger();
        var fromQuote = PendingRecord();
        var fromAverage = PendingRecord();
        var fromOrderPrice = PendingRecord();
        foreach (var record in new[] { fromQuote, fromAverage, fromOrderPrice })
            await ledger.Records.SaveTradeRecordAsync(record);

        await ledger.Records.ReconcileTradeRecordAsync(fromQuote, Filled("1", r =>
        {
            r.ExecutedQty = 2m;
            r.RequestedQty = 2m;
            r.CumulativeQuoteQty = 250m;
            r.AveragePrice = 99m;
            r.Price = 98m;
        }));
        await ledger.Records.ReconcileTradeRecordAsync(fromAverage, Filled("2", r =>
        {
            r.AveragePrice = 99m;
            r.Price = 98m;
        }));
        await ledger.Records.ReconcileTradeRecordAsync(fromOrderPrice, Filled("3", r =>
        {
            r.AveragePrice = 0m;
            r.Price = 98m;
        }));

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).ToDictionary(r => r.Id);
        Assert.AreEqual(125m, persisted[fromQuote.Id].ExecutedPrice, "累计成交额 ÷ 成交量优先");
        Assert.AreEqual(99m, persisted[fromAverage.Id].ExecutedPrice, "其次取成交均价");
        Assert.AreEqual(98m, persisted[fromOrderPrice.Id].ExecutedPrice,
            "最后才取委托价——适配器若只返回委托价，成交价与盈亏都会按委托价记账");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Commission_ShouldReachDailyStatsOnlyWhenChargedInUsdt()
    {
        var ledger = CreateLedger();
        var chargedInUsdt = PendingRecord();
        var chargedInUsdc = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(chargedInUsdt);
        await ledger.Records.SaveTradeRecordAsync(chargedInUsdc);

        await ledger.Records.ReconcileTradeRecordAsync(chargedInUsdt, Filled("1", r =>
        {
            r.FillCommission = 0.5m;
            r.CommissionAsset = "USDT";
        }));
        var afterUsdt = (await ledger.DailyStats.GetTodayStatsAsync()).TotalCommission;

        await ledger.Records.ReconcileTradeRecordAsync(chargedInUsdc, Filled("2", r =>
        {
            r.FillCommission = 0.7m;
            r.CommissionAsset = "USDC";
        }));
        var afterUsdc = (await ledger.DailyStats.GetTodayStatsAsync()).TotalCommission;

        Assert.AreEqual(0.5m, afterUsdt);
        Assert.AreEqual(0.5m, afterUsdc, "日统计只累计以 USDT 计价的手续费；其它币种只保留在成交记录上");
        var persisted = (await ledger.Records.GetTradeRecordsAsync()).ToDictionary(r => r.Id);
        Assert.AreEqual(0.7m, persisted[chargedInUsdc.Id].Commission);
        Assert.AreEqual("USDC", persisted[chargedInUsdc.Id].CommissionAsset);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CommissionAssetChangeAfterFeeWasRecorded_ShouldFailLoudly()
    {
        // FillCommission 是该订单的累计手续费；同一订单的手续费币种中途变化时，
        // 台账拒绝把两种币混在一起，抛异常等待人工核对（适配器必须让同一订单的手续费币种保持稳定）
        var ledger = CreateLedger();
        var record = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(record);
        await ledger.Records.ReconcileTradeRecordAsync(record, new ExchangeOrderResult
        {
            OrderId = "6",
            Status = "PARTIALLY_FILLED",
            RequestedQty = 1m,
            ExecutedQty = 0.4m,
            AveragePrice = 100m,
            FillCommission = 0.1m,
            CommissionAsset = "USDT"
        });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ledger.Records.ReconcileTradeRecordAsync(record,
            new ExchangeOrderResult
            {
                OrderId = "6",
                Status = "FILLED",
                RequestedQty = 1m,
                ExecutedQty = 1m,
                AveragePrice = 100m,
                FillCommission = 0.3m,
                CommissionAsset = "BNB"
            }));

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.PartiallyFilled, persisted.Status, "失败时整笔回写回滚，不留下半截状态");
        Assert.AreEqual(0.4m, persisted.ExecutedQty);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Reconcile_ShouldBeIdempotentAndNeverRegressExecutedQuantity()
    {
        var ledger = CreateLedger();
        var record = PendingRecord();
        await ledger.Records.SaveTradeRecordAsync(record);
        var fill = Filled("5");

        await ledger.Records.ReconcileTradeRecordAsync(record, fill);
        await ledger.Records.ReconcileTradeRecordAsync(record, fill);
        await ledger.Records.ReconcileTradeRecordAsync(record, new ExchangeOrderResult
        {
            OrderId = "5",
            Status = "PARTIALLY_FILLED",
            RequestedQty = 1m,
            ExecutedQty = 0.4m,
            AveragePrice = 100m
        });

        var persisted = (await ledger.Records.GetTradeRecordsAsync()).Single();
        Assert.AreEqual(TradeRecordStatus.Filled, persisted.Status, "终态不会被迟到的旧状态覆盖");
        Assert.AreEqual(1m, persisted.ExecutedQty);
        var openPositions = await ledger.Positions.GetOpenPositionsAsync("BTCUSDT");
        Assert.AreEqual(1m, openPositions.Sum(p => p.RemainingQuantity), "重复回写不得重复建仓");
        Assert.AreEqual(1, (await ledger.DailyStats.GetTodayStatsAsync()).TradeCount, "重复回写不得重复计数");
    }
}
