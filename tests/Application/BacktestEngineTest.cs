using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Application;

/// <summary>
/// 回测引擎口径：入场只能是信号之后的第一根日 K 开盘价，出场按持有期 / 止损 / 目标价，费用与滑点固定。
/// 固定输入必须得到固定输出，且信号发出之前的价格不得进入结果（防未来数据 / 防回看）。
/// </summary>
[TestClass]
public sealed class BacktestEngineTest
{
    private static readonly DateTime Day0 = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>信号发出于第 0 天 10:00 UTC，入场只能是第 1 天开盘。</summary>
    private static readonly DateTime SignalTime = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>所有持有期都已走完且最后一根日 K 早已收盘。</summary>
    private static readonly DateTime FarFuture = new(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static KLineData Candle(int day, decimal open, decimal? high = null, decimal? low = null, decimal? close = null)
    {
        var closePrice = close ?? open;
        return new KLineData
        {
            Timestamp = Day0.AddDays(day),
            Open = open,
            High = high ?? Math.Max(open, closePrice),
            Low = low ?? Math.Min(open, closePrice),
            Close = closePrice
        };
    }

    private static List<KLineData> FlatSeries(int days, decimal price) =>
        [.. Enumerable.Range(0, days).Select(day => Candle(day, price))];

    private static SignalRecord Signal(
        InvestmentRating rating = InvestmentRating.Buy,
        Duration? horizon = Duration.ShortTerm,
        Duration reportHorizon = Duration.ShortTerm,
        decimal? target = null,
        decimal? stop = null,
        string source = AnalystNames.Coordinator) =>
        new(
            ReportId: 1,
            AssetCode: "BTCUSDT",
            MarketType: MarketType.Crypto,
            CreatedAt: SignalTime,
            Source: source,
            Rating: rating,
            Operation: null,
            Confidence: 80f,
            Horizon: horizon,
            ReportHorizon: reportHorizon,
            TargetPriceLow: target,
            TargetPriceHigh: target,
            StopLossPrice: stop);

    private static SignalOutcome Evaluate(
        SignalRecord signal,
        List<KLineData> candles,
        SignalDirection direction = SignalDirection.Long,
        List<KLineData>? benchmark = null,
        DateTime? asOf = null) =>
        BacktestEngine.Evaluate(signal, direction, candles, benchmark ?? [], asOf ?? FarFuture);

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_Long_ShouldEnterAtNextCandleOpenAndExitAtHoldingPeriodClose()
    {
        // 第 1 天开盘 100 入场；短期持有 5 根（第 1~5 天），第 5 天收盘 110 出场
        var candles = new List<KLineData> { Candle(0, 100m) };
        candles.AddRange(Enumerable.Range(1, 5).Select(day => Candle(day, 100m, high: 110m, low: 100m, close: day == 5 ? 110m : 100m)));
        candles.Add(Candle(6, 500m));

        var outcome = Evaluate(Signal(), candles);

        Assert.AreEqual(SignalOutcomeStatus.Settled, outcome.Status);
        Assert.AreEqual(SignalExitReason.HoldingPeriodEnd, outcome.ExitReason);
        Assert.AreEqual(Day0.AddDays(1), outcome.EntryTime);
        Assert.AreEqual(100m, outcome.EntryPrice);
        Assert.AreEqual(Day0.AddDays(5), outcome.ExitTime);
        Assert.AreEqual(110m, outcome.ExitPrice);
        // 入场滑点 +0.05%、出场滑点 -0.05%，再扣双边手续费 2 × 0.1%：
        // (109.945 - 100.05) / 100.05 - 0.002
        Assert.AreEqual(0.0969005m, outcome.NetReturn!.Value, 0.000001m);
        Assert.IsTrue(outcome.IsHit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_Short_ShouldProfitFromFall()
    {
        var candles = new List<KLineData> { Candle(0, 100m) };
        candles.AddRange(Enumerable.Range(1, 5).Select(day => Candle(day, 100m, high: 100m, low: 90m, close: day == 5 ? 90m : 100m)));

        var outcome = Evaluate(Signal(InvestmentRating.Sell), candles, SignalDirection.Short);

        // 空头入场 99.95、出场 90.045：(99.95 - 90.045) / 99.95 - 0.002
        Assert.AreEqual(0.0970995m, outcome.NetReturn!.Value, 0.000001m);
        Assert.IsTrue(outcome.IsHit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_ShouldNotUsePricesFromBeforeTheSignalWasIssued()
    {
        // 信号当天（第 0 天）的价格极端：开盘 1、最低 1、最高 1000。这些都发生在信号之前或同一天，不可成交；
        // 若引擎把信号当天价格带进入场或止损 / 目标判定，结果会被明显污染。
        var candles = new List<KLineData> { Candle(0, 1m, high: 1000m, low: 1m, close: 100m) };
        candles.AddRange(Enumerable.Range(1, 5).Select(day => Candle(day, 100m)));

        var outcome = Evaluate(Signal(target: 150m, stop: 50m), candles);

        Assert.AreEqual(SignalOutcomeStatus.Settled, outcome.Status);
        Assert.AreEqual(SignalExitReason.HoldingPeriodEnd, outcome.ExitReason, "信号当天的极端价不应触发止损或目标价");
        Assert.AreEqual(Day0.AddDays(1), outcome.EntryTime);
        Assert.AreEqual(100m, outcome.EntryPrice, "入场价必须是信号之后第一根日 K 的开盘价");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenTargetTouched_ShouldExitAtTargetPrice()
    {
        var candles = new List<KLineData> { Candle(0, 100m), Candle(1, 100m), Candle(2, 100m, high: 125m, low: 99m, close: 120m) };
        candles.AddRange(Enumerable.Range(3, 4).Select(day => Candle(day, 80m)));

        var outcome = Evaluate(Signal(target: 120m), candles);

        Assert.AreEqual(SignalExitReason.TargetHit, outcome.ExitReason);
        Assert.AreEqual(120m, outcome.ExitPrice);
        Assert.AreEqual(Day0.AddDays(2), outcome.ExitTime);
        Assert.IsTrue(outcome.HadTarget);
        Assert.IsTrue(outcome.TargetReached);
        Assert.IsTrue(outcome.IsHit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenStopAndTargetTouchedInSameCandle_ShouldSettleAtStop()
    {
        // 日线分辨不出先后：同一根 K 线两者都触及时按止损算（保守）
        var candles = new List<KLineData> { Candle(0, 100m), Candle(1, 100m, high: 130m, low: 85m, close: 100m) };
        candles.AddRange(Enumerable.Range(2, 5).Select(day => Candle(day, 100m)));

        var outcome = Evaluate(Signal(target: 120m, stop: 90m), candles);

        Assert.AreEqual(SignalExitReason.StopLossHit, outcome.ExitReason);
        Assert.AreEqual(90m, outcome.ExitPrice);
        Assert.IsFalse(outcome.IsHit);
        Assert.IsFalse(outcome.TargetReached, "止损先触发时目标价不算达成");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WithTargetOrStopOnWrongSide_ShouldIgnoreThem()
    {
        // 多头的目标价低于入场价、止损价高于入场价都是无效输入：忽略，不能在入场瞬间"达成"或"止损"
        var outcome = Evaluate(Signal(target: 90m, stop: 110m), FlatSeries(7, 100m));

        Assert.AreEqual(SignalExitReason.HoldingPeriodEnd, outcome.ExitReason);
        Assert.IsFalse(outcome.HadTarget);
        Assert.IsNull(outcome.TargetReached);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_ShortWithTargetBelowEntry_ShouldTriggerOnLow()
    {
        var candles = new List<KLineData> { Candle(0, 100m), Candle(1, 100m), Candle(2, 100m, high: 101m, low: 79m, close: 85m) };
        candles.AddRange(Enumerable.Range(3, 4).Select(day => Candle(day, 120m)));

        var outcome = Evaluate(Signal(InvestmentRating.Sell, target: 80m), candles, SignalDirection.Short);

        Assert.AreEqual(SignalExitReason.TargetHit, outcome.ExitReason);
        Assert.AreEqual(80m, outcome.ExitPrice);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WithoutAnyCandleAfterSignal_ShouldBePendingWithoutEntry()
    {
        // 信号当天发出，下一根日 K 还没开：没有入场价
        var outcome = Evaluate(Signal(), [Candle(0, 100m)]);

        Assert.AreEqual(SignalOutcomeStatus.Pending, outcome.Status);
        Assert.IsNull(outcome.EntryPrice);
        Assert.IsNull(outcome.NetReturn);
        Assert.IsNull(outcome.IsHit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenHoldingWindowNotFinished_ShouldBePendingWithEntry()
    {
        // 短期需要第 1~5 天五根日 K，当前只走到第 3 天
        var outcome = Evaluate(Signal(), FlatSeries(4, 100m), asOf: Day0.AddDays(4));

        Assert.AreEqual(SignalOutcomeStatus.Pending, outcome.Status);
        Assert.AreEqual(100m, outcome.EntryPrice);
        Assert.IsNull(outcome.NetReturn);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenLastWindowCandleStillInProgress_ShouldNotSettleAtItsProvisionalClose()
    {
        // 第 5 天的日 K 存在但还没收盘（asOf 在当天中段），收盘价只是最新价，不能当出场价
        var candles = FlatSeries(6, 100m);
        candles[5] = Candle(5, 100m, high: 100m, low: 100m, close: 150m);

        var outcome = Evaluate(Signal(), candles, asOf: Day0.AddDays(5).AddHours(12));

        Assert.AreEqual(SignalOutcomeStatus.Pending, outcome.Status);

        var finished = Evaluate(Signal(), candles, asOf: Day0.AddDays(6));
        Assert.AreEqual(SignalOutcomeStatus.Settled, finished.Status, "收盘后同一份行情应当结算");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenInProgressCandleTouchesStop_ShouldSettleEarly()
    {
        // 盘中已经出现的最低价是真实发生过的，持有期没走完也应按止损出场
        var candles = FlatSeries(3, 100m);
        candles[2] = Candle(2, 100m, high: 100m, low: 85m, close: 95m);

        var outcome = Evaluate(Signal(stop: 90m), candles, asOf: Day0.AddDays(2).AddHours(6));

        Assert.AreEqual(SignalExitReason.StopLossHit, outcome.ExitReason);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenSeriesStartsAfterSignalDay_ShouldBeNoPriceData()
    {
        // 行情第一根在信号日之后：无法确认哪根是"信号之后的第一根日 K"
        var candles = new List<KLineData> { Candle(2, 100m), Candle(3, 100m) };

        Assert.AreEqual(SignalOutcomeStatus.NoPriceData, Evaluate(Signal(), candles).Status);
        Assert.AreEqual(SignalOutcomeStatus.NoPriceData, Evaluate(Signal(), []).Status);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_ShouldComputeBenchmarkReturnOverSameWindow()
    {
        var candles = FlatSeries(7, 100m);
        var benchmark = new List<KLineData> { Candle(0, 50m), Candle(1, 50m) };
        benchmark.AddRange(Enumerable.Range(2, 4).Select(day => Candle(day, 55m)));
        benchmark.Add(Candle(6, 60m, close: 60m));
        benchmark[5] = Candle(5, 55m, close: 60m);

        var outcome = Evaluate(Signal(), candles, benchmark: benchmark);

        // 基准：第 1 天开盘 50 → 第 5 天收盘 60，毛收益、不扣费用
        Assert.AreEqual(0.2m, outcome.BenchmarkReturn!.Value, 0.000001m);
        Assert.AreEqual(outcome.NetReturn - 0.2m, outcome.ExcessReturn);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_WhenBenchmarkMissingExitDay_ShouldHaveNoBenchmarkReturn()
    {
        var benchmark = new List<KLineData> { Candle(0, 50m), Candle(1, 50m) };

        var outcome = Evaluate(Signal(), FlatSeries(7, 100m), benchmark: benchmark);

        Assert.IsNull(outcome.BenchmarkReturn);
        Assert.IsNull(outcome.ExcessReturn);
        Assert.AreEqual(SignalOutcomeStatus.Settled, outcome.Status, "基准缺失不影响信号自身的结算");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(Duration.ShortTerm, 5)]
    [DataRow(Duration.MediumTerm, 20)]
    [DataRow(Duration.LongTerm, 60)]
    public void HoldingDays_ShouldMapHorizonToCalendarDays(Duration horizon, int expectedDays)
    {
        Assert.AreEqual(expectedDays, BacktestEngine.HoldingDays(horizon));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Evaluate_AnalystWithoutHorizon_ShouldFallBackToReportHorizon()
    {
        // 分析师没给周期、报告里协调分析师给的是中期：持有 20 根而不是 5 根
        var signal = Signal(
            horizon: null,
            reportHorizon: Duration.MediumTerm,
            source: AnalystNames.Technical);
        var candles = FlatSeries(7, 100m);

        var outcome = Evaluate(signal, candles);

        Assert.AreEqual(SignalOutcomeStatus.Pending, outcome.Status, "20 根没走完，不能按 5 根结算");
        Assert.AreEqual(Duration.MediumTerm, signal.EffectiveHorizon);
    }
}
