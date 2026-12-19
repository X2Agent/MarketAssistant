using System.Text.Json;
using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Archive;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// signals 旁表：与报告同事务写入、旧报告幂等补录、市场未知的报告保持未知、坏数据不拖垮整页。
/// 全部使用临时数据库，不碰开发者本机的 market.db。
/// </summary>
[TestClass]
public sealed class ReportArchiveSignalsTest
{
    private TemporaryDirectory _directory = null!;
    private string _dbPath = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = new TemporaryDirectory();
        _dbPath = Path.Combine(_directory.Path, "market.db");
    }

    [TestCleanup]
    public void Cleanup()
    {
        _directory.Dispose();
    }

    private ReportArchiveService CreateService() =>
        new(NullLogger<ReportArchiveService>.Instance, _dbPath);

    private static MarketAnalysisReport CreateReport(
        string symbol = "BTCUSDT",
        MarketType? market = MarketType.Crypto,
        DateTime? createdAt = null,
        InvestmentRating rating = InvestmentRating.Buy,
        List<AnalystSignalSnapshot>? analystSignals = null) =>
        new()
        {
            AssetSymbol = symbol,
            MarketType = market,
            CreatedAt = createdAt ?? new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
            CoordinatorResult = new CoordinatorResult
            {
                InvestmentRating = rating,
                OverallScore = 7.5f,
                ConfidencePercentage = 70f,
                TimeHorizon = Duration.MediumTerm,
                TargetPriceValue = 0.00001234m
            },
            AnalystSignals = analystSignals ??
            [
                new AnalystSignalSnapshot
                {
                    AnalystName = AnalystNames.Technical,
                    Rating = InvestmentRating.Buy,
                    Confidence = 66f,
                    Horizon = Duration.ShortTerm,
                    StopLossPrice = 0.00000999m
                },
                new AnalystSignalSnapshot { AnalystName = AnalystNames.Sentiment, Operation = OperationRecommendation.Sell }
            ]
        };

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveAsync_ShouldWriteReportAndItsSignalsAndRoundTripFields()
    {
        var service = CreateService();
        await service.SaveAsync(CreateReport());

        var reportId = (await service.GetSummariesAsync("BTCUSDT"))[0].Id;
        var signals = await service.GetSignalsAsync(MarketType.Crypto);

        Assert.HasCount(3, signals);
        Assert.IsTrue(signals.All(signal => signal.ReportId == reportId));

        var coordinator = signals.Single(signal => signal.IsCoordinator);
        Assert.AreEqual("BTCUSDT", coordinator.AssetCode);
        Assert.AreEqual(InvestmentRating.Buy, coordinator.Rating);
        Assert.AreEqual(70f, coordinator.Confidence);
        Assert.AreEqual(Duration.MediumTerm, coordinator.Horizon);
        Assert.AreEqual(0.00001234m, coordinator.TargetPrice, "低价币的目标价不能被浮点列截断");
        Assert.AreEqual(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc), coordinator.CreatedAt);
        Assert.AreEqual(DateTimeKind.Utc, coordinator.CreatedAt.Kind);

        var technical = signals.Single(signal => signal.Source == AnalystNames.Technical);
        Assert.AreEqual(0.00000999m, technical.StopLossPrice);
        Assert.AreEqual(Duration.ShortTerm, technical.Horizon);

        var sentiment = signals.Single(signal => signal.Source == AnalystNames.Sentiment);
        Assert.IsNull(sentiment.Rating);
        Assert.AreEqual(OperationRecommendation.Sell, sentiment.Operation);
        Assert.IsNull(sentiment.Horizon);
        Assert.AreEqual(Duration.MediumTerm, sentiment.ReportHorizon);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveAsync_WhenSignalInsertFails_ShouldRollBackTheReportToo()
    {
        var service = CreateService();
        // 先让表结构建好，再用触发器让所有信号写入失败，模拟"报告写进去了、信号写失败"的半成品场景
        await service.SaveAsync(CreateReport(symbol: "ETHUSDT"));
        await ExecuteAsync("""
            CREATE TRIGGER fail_signal_insert BEFORE INSERT ON signals
            BEGIN SELECT RAISE(ABORT, 'signal insert failed'); END;
            """);

        await Assert.ThrowsAsync<SqliteException>(() => service.SaveAsync(CreateReport(symbol: "BTCUSDT")));

        Assert.AreEqual(1L, await ScalarAsync("SELECT COUNT(*) FROM reports"), "信号写入失败时报告必须一并回滚");
        Assert.AreEqual(0L, await ScalarAsync("SELECT COUNT(*) FROM reports WHERE asset_code = 'BTCUSDT'"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SaveAsync_ShouldRaiseReportSavedOnlyAfterCommit()
    {
        var service = CreateService();
        long signalsAtEvent = -1;
        service.ReportSaved += _ => signalsAtEvent = ScalarAsync("SELECT COUNT(*) FROM signals").GetAwaiter().GetResult();

        await service.SaveAsync(CreateReport());

        Assert.AreEqual(3L, signalsAtEvent, "订阅方收到事件时，报告与信号都应已提交");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSignalsAsync_ShouldBackfillReportsThatHaveNoSignalRowsIdempotently()
    {
        var service = CreateService();
        await service.SaveAsync(CreateReport());
        // 模拟升级前归档的报告：reports 里有，signals 里没有
        await ExecuteAsync("DELETE FROM signals");
        Assert.AreEqual(0L, await ScalarAsync("SELECT COUNT(*) FROM signals"));

        var first = await service.GetSignalsAsync(MarketType.Crypto);
        var second = await service.GetSignalsAsync(MarketType.Crypto);

        Assert.HasCount(3, first, "补录应还原协调分析师与各分析师的信号");
        Assert.HasCount(3, second, "重复读取不得重复补录");
        Assert.AreEqual(3L, await ScalarAsync("SELECT COUNT(*) FROM signals"));
        Assert.AreEqual(0.00001234m, first.Single(signal => signal.IsCoordinator).TargetPrice);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSignalsAsync_ShouldNotTouchReportsThatAlreadyHaveSignals()
    {
        var service = CreateService();
        await service.SaveAsync(CreateReport());
        // 手工改动一条已有信号，补录若重写已有报告的信号就会把它盖回去
        await ExecuteAsync("UPDATE signals SET confidence = 11 WHERE source = 'CoordinatorAnalyst'");

        var signals = await service.GetSignalsAsync(MarketType.Crypto);

        Assert.AreEqual(11f, signals.Single(signal => signal.IsCoordinator).Confidence);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Backfill_ReportWithUnknownMarket_ShouldStayUnknownAndNeverBeInferredFromTheCode()
    {
        var service = CreateService();
        // 代码看起来像币，但报告没有记录市场：必须保持未知，不进任何按市场的统计
        await service.SaveAsync(CreateReport(symbol: "BTCUSDT", market: null));
        await ExecuteAsync("DELETE FROM signals");

        var crypto = await service.GetSignalsAsync(MarketType.Crypto);

        Assert.IsEmpty(crypto);
        Assert.AreEqual(3L, await ScalarAsync("SELECT COUNT(*) FROM signals WHERE market_type IS NULL"), "补录后市场仍为 NULL");
        Assert.AreEqual(0L, await ScalarAsync("SELECT COUNT(*) FROM signals WHERE market_type IS NOT NULL"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSignalsAsync_ShouldFilterByMarketAndAssetCode()
    {
        var service = CreateService();
        await service.SaveAsync(CreateReport(symbol: "btc/usdt"));
        await service.SaveAsync(CreateReport(symbol: "ETH"));
        await service.SaveAsync(CreateReport(symbol: "600519", market: MarketType.AShare));

        Assert.HasCount(6, await service.GetSignalsAsync(MarketType.Crypto));
        Assert.HasCount(3, await service.GetSignalsAsync(MarketType.AShare));
        var btcOnly = await service.GetSignalsAsync(MarketType.Crypto, "BTCUSDT");
        Assert.HasCount(3, btcOnly, "BTC/USDT 与 BTCUSDT 归并为同一标的");
        Assert.IsTrue(btcOnly.All(signal => signal.AssetCode == "BTCUSDT"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Backfill_WhenOneReportJsonIsUnreadable_ShouldSkipItAndKeepTheRest()
    {
        var service = CreateService();
        await service.SaveAsync(CreateReport(symbol: "BTCUSDT"));
        await ExecuteAsync("DELETE FROM signals");
        await ExecuteAsync("""
            INSERT INTO reports (asset_code, market_type, rating, score, created_at, report_json)
            VALUES ('BROKEN', 0, 1, 5, '2026-10-01T00:00:00.0000000Z', '{ this is not json');
            """);

        var signals = await service.GetSignalsAsync(MarketType.Crypto);

        Assert.HasCount(3, signals, "坏报告被跳过，其余报告照常补录");
        Assert.AreEqual(0L, await ScalarAsync("SELECT COUNT(*) FROM signals WHERE asset_code = 'BROKEN'"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSignalsAsync_ShouldReturnSignalsInTimeOrder()
    {
        var service = CreateService();
        var day = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        await service.SaveAsync(CreateReport(createdAt: day.AddDays(2)));
        await service.SaveAsync(CreateReport(createdAt: day));
        await service.SaveAsync(CreateReport(createdAt: day.AddDays(1)));

        var times = (await service.GetSignalsAsync(MarketType.Crypto)).Select(signal => signal.CreatedAt).ToList();

        CollectionAssert.AreEqual(times.OrderBy(time => time).ToList(), times);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSignalsAsync_WhenCancelled_ShouldThrowInsteadOfReturningEmpty()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.GetSignalsAsync(MarketType.Crypto, cancellationToken: cts.Token));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ReportJson_ShouldRoundTripSignalFieldsUsedByBackfill()
    {
        // 补录依赖报告 JSON 里的分析师信号与协调结果字段；序列化契约变动会让旧报告补录出空信号
        var report = CreateReport();

        var restored = JsonSerializer.Deserialize<MarketAnalysisReport>(JsonSerializer.Serialize(report))!;

        Assert.AreEqual(MarketType.Crypto, restored.MarketType);
        Assert.HasCount(2, restored.AnalystSignals);
        Assert.AreEqual(0.00001234m, restored.CoordinatorResult.TargetPriceValue);
        Assert.AreEqual(Duration.MediumTerm, restored.CoordinatorResult.TimeHorizon);
    }
}
