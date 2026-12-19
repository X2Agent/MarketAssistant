using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Moq;
using static TestMarketAssistant.Application.TrackRecordHarness;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

/// <summary>
/// 战绩服务的组装行为：真实归档库（临时目录）+ 假的日 K 服务。重点是失败隔离、基准缺失、缓存与同日去重，
/// 以及 AI 策略影子战绩的只读展示。
/// </summary>
[TestClass]
public sealed class TrackRecordServiceTest
{
    private TrackRecordHarness _harness = null!;

    [TestInitialize]
    public void Setup() => _harness = new TrackRecordHarness();

    [TestCleanup]
    public void Cleanup() => _harness.Dispose();

    private TrackRecordService Service => _harness.Service;

    private FakeKLineService KLines => _harness.KLines;

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSymbolRecordAsync_ShouldCountOnlyThatSymbolsCoordinatorSignals()
    {
        KLines.Series["BTCUSDT"] = RisingSeries();
        KLines.Series["ETHUSDT"] = RisingSeries();
        await _harness.SeedAsync("BTCUSDT", Day0.AddHours(10), analystSignals: TwoAnalysts());
        await _harness.SeedAsync("BTCUSDT", Day0.AddDays(1).AddHours(10), analystSignals: TwoAnalysts());
        await _harness.SeedAsync("ETHUSDT", Day0.AddHours(10));

        var record = await Service.GetSymbolRecordAsync("btc/usdt");

        Assert.IsNotNull(record);
        Assert.AreEqual(2, record.Settled, "分析师信号与其他标的不计入该标的的综合评级战绩");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSymbolRecordAsync_ChainToken_ShouldMatchAnyWritingAndRequestPoolKLinesByKey()
    {
        const string key = "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933";
        KLines.Series[key] = RisingSeries();
        await _harness.SeedAsync("ethereum:0x6982508145454CE325DDBE47A25D4EC3D2311933", Day0.AddHours(10));

        var record = await Service.GetSymbolRecordAsync("Ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933");

        Assert.IsNotNull(record);
        Assert.AreEqual(1, record.Settled, "报告里写成大写地址、查询时写成别的大小写，仍是同一个标的");
        Assert.Contains(key, KLines.Requests, "日 K 按规范键请求（链上代币在行情服务里走 DEX 主池）");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSymbolRecordAsync_WithoutDirectionalCoordinatorSignals_ShouldReturnNullWithoutPriceRequests()
    {
        await _harness.SeedAsync("BTCUSDT", Day0.AddHours(10), InvestmentRating.Hold);

        Assert.IsNull(await Service.GetSymbolRecordAsync("BTCUSDT"), "只有'持有'的标的没有可检验的方向");
        Assert.IsNull(await Service.GetSymbolRecordAsync("DOGEUSDT"), "从未分析过的标的没有战绩");
        Assert.IsEmpty(KLines.Requests);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetSymbolRecordAsync_WhenPricesFail_ShouldReportNoPriceDataInsteadOfThrowing()
    {
        KLines.Failing.Add("BTCUSDT");
        await _harness.SeedAsync("BTCUSDT", Day0.AddHours(10));

        var record = await Service.GetSymbolRecordAsync("BTCUSDT");

        Assert.IsNotNull(record);
        Assert.AreEqual(0, record.Settled);
        Assert.AreEqual(1, record.NoPriceData);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetAiStrategyRecordsAsync_ShouldOnlyListAiStrategiesAndPreflightAsIfShadowModeWereOff()
    {
        var shadowStrategy = new TradingStrategy
        {
            Id = "ai-shadow",
            Symbol = "BTCUSDT",
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Active,
            CustomParams = """{"ShadowMode": true}"""
        };
        var thinSample = new TradingStrategy { Id = "ai-thin", Symbol = "ETHUSDT", Type = StrategyType.AISignal };
        _harness.TradingData
            .Setup(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                shadowStrategy,
                thinSample,
                new TradingStrategy { Id = "stop", Symbol = "BTCUSDT", Type = StrategyType.StopLoss },
                new TradingStrategy { Id = "grid", Symbol = "BTCUSDT", Type = StrategyType.GridTrading }
            ]);
        SetupShadowTrades("ai-shadow", wins: 20, losses: 10);
        SetupShadowTrades("ai-thin", wins: 3, losses: 2);

        var records = await Service.GetAiStrategyRecordsAsync(TradingRuntimeTestKit.TestEnvironment);

        Assert.HasCount(2, records);
        var shadow = records.Single(record => record.Symbol == "BTCUSDT");
        Assert.IsTrue(shadow.ShadowMode);
        Assert.AreEqual(30, shadow.Shadow.ClosedTrades);
        Assert.IsTrue(shadow.Preflight.Allowed, "预检看的是'若关闭影子模式闸门是否放行'，而不是当前影子状态");

        var thin = records.Single(record => record.Symbol == "ETHUSDT");
        Assert.IsFalse(thin.ShadowMode, "没有参数的策略按默认值（非影子）展示，不能因解析为空而崩溃");
        Assert.IsFalse(thin.Preflight.Allowed);
        Assert.AreEqual(5, thin.Preflight.SampleSize);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetAiStrategyRecordsAsync_WithCorruptedParams_ShouldStillListTheStrategy()
    {
        _harness.TradingData
            .Setup(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TradingStrategy { Id = "ai-broken", Symbol = "BTCUSDT", Type = StrategyType.AISignal, CustomParams = "{ not json" }]);

        var records = await Service.GetAiStrategyRecordsAsync(TradingRuntimeTestKit.TestEnvironment);

        Assert.HasCount(1, records);
        Assert.IsFalse(records[0].ShadowMode);
        Assert.AreEqual(0, records[0].Shadow.ClosedTrades);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetAiStrategyRecordsAsync_WithoutStrategies_ShouldReturnEmpty()
    {
        Assert.IsEmpty(await Service.GetAiStrategyRecordsAsync(TradingRuntimeTestKit.TestEnvironment));
    }

    private void SetupShadowTrades(string strategyId, int wins, int losses)
    {
        var baseTime = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var trades = new List<ShadowTrade>();
        for (var index = 0; index < wins + losses; index++)
        {
            var pnl = index < wins ? 2m : -1m;
            trades.Add(new ShadowTrade(
                strategyId, "BTCUSDT", OrderSide.Sell, 1m, 100m, 0.1m, pnl, 1m, baseTime.AddHours(index)));
        }

        _harness.Shadow
            .Setup(service => service.LoadAsync(strategyId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(trades);
    }
}
