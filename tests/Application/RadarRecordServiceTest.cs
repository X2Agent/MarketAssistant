using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 雷达机会战绩服务的单元测试：真实 SQLite（临时目录）+ 假的已结算资金费来源。
/// 覆盖落库往返与 UTC、同一机会窗口内只记一次、窗口走完后只评估一次并落库、取数失败保持待评估且逐条隔离、窗口内没有结算记为无数据，
/// 以及并行评估：两侧同时取数、到期记录有并发上限、结果不会串到别的记录上。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class RadarRecordServiceTest
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private readonly TemporaryDirectory _directory = new();
    private readonly FakeSettledFundingSource _funding = new();

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    private RadarRecordService CreateService() =>
        new(NullLogger<RadarRecordService>.Instance, _funding, Path.Combine(_directory.Path, "market.db"));

    private static SettledFunding After(TimeSpan elapsed, decimal rate) => new(CreatedAt + elapsed, rate);

    private static SettledFunding[] EveryEightHours(int count, decimal rate) =>
        [.. Enumerable.Range(1, count).Select(index => After(TimeSpan.FromHours(8 * index), rate))];

    /// <summary>毛年化 36.5% = 每天 10 bps，30 天 300 bps，7 天预期 70 bps；成本 30 bps，净年化 32.85% 越过默认阈值。</summary>
    private static ArbitrageOpportunity Btc() => RadarTestData.FundingSpread("BTC", 36.5m);

    [TestMethod]
    public async Task RecordAsync_PersistsTheOpportunityAcrossInstancesInUtc()
    {
        var service = CreateService();
        var sameInstantAtPlusEight = new DateTimeOffset(2026, 3, 1, 16, 0, 0, TimeSpan.FromHours(8));

        await service.RecordAsync([Btc()], sameInstantAtPlusEight);
        var overview = await CreateService().GetOverviewAsync(CreatedAt + TimeSpan.FromDays(1));

        var record = overview.Pending.Single();
        Assert.AreEqual(CreatedAt, record.CreatedAt);
        Assert.AreEqual(TimeSpan.Zero, record.CreatedAt.Offset, "读回的时间必须是 UTC，不能被当成本地时间");
        Assert.AreEqual(CreatedAt + Window, record.WindowEnd);
        Assert.AreEqual(ArbitrageKind.FundingSpread, record.Kind);
        Assert.AreEqual("BTC", record.Symbol);
        Assert.AreEqual("空 Hyperliquid / 多 Binance", record.Structure);
        Assert.AreEqual(new OpportunityLeg("Hyperliquid", "BTC"), record.IncomeLeg);
        Assert.AreEqual(new OpportunityLeg("Binance", "BTCUSDT"), record.PayLeg);
        Assert.AreEqual(70m, record.ExpectedGrossBps, "7 天预期 = 30 天毛收益 300 bps × 7 ÷ 30");
        Assert.AreEqual(30m, record.CostBps);
        Assert.AreEqual(RadarRecordStatus.Pending, record.Status);
        Assert.IsNull(record.RealizedGrossBps);
        Assert.IsNull(record.SettlementCount);
        Assert.HasCount(0, _funding.Requests, "窗口没走完不取数");
    }

    [TestMethod]
    public async Task RecordAsync_SpotPerp_HasNoPayLeg()
    {
        var service = CreateService();

        await service.RecordAsync([RadarTestData.SpotPerpCarry("ETH", 36.5m, new OpportunityLeg("Binance", "ETHUSDT"))], CreatedAt);
        var overview = await service.GetOverviewAsync(CreatedAt);

        var record = overview.Pending.Single();
        Assert.AreEqual(ArbitrageKind.SpotPerpCarry, record.Kind);
        Assert.AreEqual(new OpportunityLeg("Binance", "ETHUSDT"), record.IncomeLeg);
        Assert.IsNull(record.PayLeg);
    }

    [TestMethod]
    public async Task RecordAsync_SameKeyInsideTheWindow_IsRecordedOnce_AndAgainWhenTheWindowEnds()
    {
        var service = CreateService();

        await service.RecordAsync([Btc(), RadarTestData.FundingSpread("ETH", 36.5m)], CreatedAt);
        await service.RecordAsync([Btc()], CreatedAt + TimeSpan.FromDays(3));
        await service.RecordAsync([Btc()], CreatedAt + Window - TimeSpan.FromSeconds(1));
        var insideTheWindow = await service.GetOverviewAsync(CreatedAt);
        await service.RecordAsync([Btc()], CreatedAt + Window);
        var afterTheWindow = await service.GetOverviewAsync(CreatedAt);

        Assert.AreEqual(2, insideTheWindow.Summary.Total, "同一机会持续存在不能重复计数；不同标的各记一条");
        Assert.AreEqual(3, afterTheWindow.Summary.Total, "窗口首尾相接：上一条评估窗口走完后，仍然存在的机会才记下一条");
    }

    [TestMethod]
    public async Task RecordAsync_SameSymbolWithDifferentStructure_IsADifferentOpportunity()
    {
        var service = CreateService();
        var otherDirection = RadarTestData.FundingSpread(
            "BTC", 36.5m, new OpportunityLeg("OKX", "BTC-USDT-SWAP"), new OpportunityLeg("Binance", "BTCUSDT"));

        await service.RecordAsync([Btc(), otherDirection], CreatedAt);
        var overview = await service.GetOverviewAsync(CreatedAt);

        Assert.AreEqual(2, overview.Summary.Total);
    }

    [TestMethod]
    public async Task GetOverviewAsync_WhenTheWindowEnds_EvaluatesOnceAndPersistsTheResult()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);
        _funding.Add(
            "Hyperliquid",
            "BTC",
            After(TimeSpan.Zero, 0.0100m),
            After(TimeSpan.FromHours(8), 0.0004m),
            After(TimeSpan.FromHours(16), 0.0004m),
            After(Window, 0.0004m),
            After(Window + TimeSpan.FromHours(8), 0.0100m));
        _funding.Add("Binance", "BTCUSDT", EveryEightHours(3, 0.0001m));

        var overview = await service.GetOverviewAsync(CreatedAt + Window);

        var record = overview.Evaluated.Single();
        Assert.AreEqual(RadarRecordStatus.Settled, record.Status);
        Assert.AreEqual(9m, record.RealizedGrossBps, "(0.0012 − 0.0003) × 10 000：窗口起点已结算与终点之后的不计");
        Assert.AreEqual(3, record.SettlementCount);
        Assert.AreEqual(9m / 70m, record.RealizationRatio);
        Assert.AreEqual(0, overview.EvaluationFailures);
        Assert.AreEqual(1, overview.NewlyEvaluated);
        Assert.IsEmpty(overview.Pending);
        Assert.AreEqual(1, overview.Summary.Settled);
        Assert.AreEqual(1, overview.Summary.GrossPositive);
        Assert.AreEqual(1, overview.Summary.CostCovered, "9 bps 外推到 30 天是 38.6 bps，盖过 30 bps 的一次性成本");
        Assert.AreEqual(0, overview.Summary.Pending);
        Assert.HasCount(2, _funding.Requests);
        Assert.AreEqual(("Hyperliquid", "BTC", CreatedAt, CreatedAt + Window), _funding.Requests[0], "收取侧按记录的场所与合约取数，窗口是 (记录时刻, +7 天]");
        Assert.AreEqual(("Binance", "BTCUSDT", CreatedAt, CreatedAt + Window), _funding.Requests[1]);

        var again = await service.GetOverviewAsync(CreatedAt + Window + TimeSpan.FromDays(1));
        var reopened = await CreateService().GetOverviewAsync(CreatedAt + Window + TimeSpan.FromDays(2));

        Assert.HasCount(2, _funding.Requests, "评估结果已落库，之后再打开页面（含重启后）不再取数");
        Assert.AreEqual(0, again.NewlyEvaluated, "已评估的记录不会在再次刷新时重复计入");
        Assert.AreEqual(0, reopened.NewlyEvaluated);
        Assert.AreEqual(RadarRecordStatus.Settled, reopened.Evaluated.Single().Status);
        Assert.AreEqual(9m, reopened.Evaluated.Single().RealizedGrossBps);
    }

    [TestMethod]
    public async Task GetOverviewAsync_FetchFailure_KeepsRecordPendingAndRetriesNextTime()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);
        _funding.Add("Hyperliquid", "BTC", EveryEightHours(3, 0.0004m));
        _funding.Add("Binance", "BTCUSDT", EveryEightHours(3, 0.0001m));
        _funding.FailingVenues.Add("Hyperliquid");

        var failed = await service.GetOverviewAsync(CreatedAt + Window);

        Assert.AreEqual(1, failed.EvaluationFailures, "取数失败不是没有数据，要让页面能说出来");
        Assert.AreEqual(0, failed.NewlyEvaluated, "取数失败不算评估过");
        Assert.AreEqual(RadarRecordStatus.Pending, failed.Pending.Single().Status);
        Assert.IsEmpty(failed.Evaluated);
        Assert.AreEqual(1, failed.Summary.Pending);
        Assert.AreEqual(0, failed.Summary.NoData);

        _funding.FailingVenues.Clear();
        var retried = await service.GetOverviewAsync(CreatedAt + Window);

        Assert.AreEqual(0, retried.EvaluationFailures);
        Assert.AreEqual(1, retried.NewlyEvaluated);
        Assert.AreEqual(RadarRecordStatus.Settled, retried.Evaluated.Single().Status);
        Assert.AreEqual(9m, retried.Evaluated.Single().RealizedGrossBps);
    }

    [TestMethod]
    public async Task GetOverviewAsync_OneRecordFailing_DoesNotBlockTheOthers()
    {
        var service = CreateService();
        var okxCarry = RadarTestData.SpotPerpCarry("ETH", 36.5m, new OpportunityLeg("OKX", "ETH-USDT-SWAP"));
        await service.RecordAsync([Btc(), okxCarry], CreatedAt);
        _funding.Add("OKX", "ETH-USDT-SWAP", EveryEightHours(3, 0.0004m));
        _funding.FailingVenues.Add("Hyperliquid");

        var overview = await service.GetOverviewAsync(CreatedAt + Window);

        Assert.AreEqual(1, overview.EvaluationFailures);
        Assert.AreEqual(1, overview.NewlyEvaluated);
        Assert.AreEqual(1, overview.Summary.Settled, "OKX 的期现记录照常评估");
        Assert.AreEqual(1, overview.Summary.Pending, "Hyperliquid 的那条保持待评估");
        Assert.AreEqual("BTC", overview.Pending.Single().Symbol);
        Assert.AreEqual(12m, overview.Evaluated.Single(record => record.Symbol == "ETH").RealizedGrossBps);
    }

    [TestMethod]
    public async Task GetOverviewAsync_RequestsBothLegsOfARecordAtTheSameTime()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);
        _funding.Add("Hyperliquid", "BTC", EveryEightHours(3, 0.0004m));
        _funding.Add("Binance", "BTCUSDT", EveryEightHours(3, 0.0001m));
        var incomeGate = _funding.Hold("Hyperliquid");

        var pending = service.GetOverviewAsync(CreatedAt + Window);
        var bothLegsInFlight = await TestWait.WaitUntilAsync(() => _funding.Requests.Count >= 2, TimeSpan.FromSeconds(5));
        incomeGate.SetResult();
        var overview = await pending;

        Assert.IsTrue(bothLegsInFlight, "收取侧还没返回时，支付侧的请求也应该已经发出");
        Assert.AreEqual(9m, overview.Evaluated.Single().RealizedGrossBps);
    }

    [TestMethod]
    public async Task GetOverviewAsync_EvaluatesDueRecordsConcurrentlyUpToTheLimit_AndKeepsEachResultOnItsOwnRecord()
    {
        var service = CreateService();
        var count = RadarRecordService.EvaluationConcurrency + 2;
        for (var index = 0; index < count; index++)
        {
            var contract = $"COIN{index}USDT";
            await service.RecordAsync([RadarTestData.SpotPerpCarry($"COIN{index}", 36.5m, new OpportunityLeg("OKX", contract))], CreatedAt);

            // 每条的费率不同，三次结算合计 (index + 1) × 3 bps，用来核对结果没有串到别的记录上
            _funding.Add("OKX", contract, EveryEightHours(3, 0.0001m * (index + 1)));
        }

        var gate = _funding.Hold("OKX");

        var pending = service.GetOverviewAsync(CreatedAt + Window);
        var reachedTheLimit = await TestWait.WaitUntilAsync(
            () => _funding.Requests.Count >= RadarRecordService.EvaluationConcurrency, TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        var inFlight = _funding.Requests.Count;
        gate.SetResult();
        var overview = await pending;

        Assert.IsTrue(reachedTheLimit, "到期记录应该同时评估，而不是一条接一条");
        Assert.AreEqual(RadarRecordService.EvaluationConcurrency, inFlight, "并发达到上限后，其余记录必须排队，不能同时压向交易所");
        Assert.AreEqual(count, overview.Summary.Settled);
        Assert.AreEqual(count, overview.NewlyEvaluated);
        Assert.HasCount(count, _funding.Requests);

        var reopened = await CreateService().GetOverviewAsync(CreatedAt + Window);
        for (var index = 0; index < count; index++)
            Assert.AreEqual((index + 1) * 3m, reopened.Evaluated.Single(record => record.Symbol == $"COIN{index}").RealizedGrossBps, $"COIN{index}");
    }

    [TestMethod]
    public async Task GetOverviewAsync_NoSettlementInTheWindow_IsNoDataAndNotRetried()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);
        _funding.Add("Hyperliquid", "BTC", After(Window + TimeSpan.FromHours(8), 0.0004m));
        _funding.Add("Binance", "BTCUSDT", EveryEightHours(3, 0.0001m));

        var overview = await service.GetOverviewAsync(CreatedAt + Window);
        await service.GetOverviewAsync(CreatedAt + Window + TimeSpan.FromDays(1));

        var record = overview.Evaluated.Single();
        Assert.AreEqual(RadarRecordStatus.NoData, record.Status, "无数据也是评估结论，进已评估一组");
        Assert.AreEqual(1, overview.NewlyEvaluated);
        Assert.IsNull(record.RealizedGrossBps, "没有数据不能当成 0 收益");
        Assert.AreEqual(1, overview.Summary.NoData);
        Assert.AreEqual(0, overview.Summary.Settled);
        Assert.HasCount(2, _funding.Requests, "窗口确实没有结算是确定的结论，不重复取数");
    }

    [TestMethod]
    public async Task GetOverviewAsync_BeforeTheWindowEnds_FetchesNothing()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);

        var overview = await service.GetOverviewAsync(CreatedAt + Window - TimeSpan.FromSeconds(1));

        Assert.AreEqual(1, overview.Summary.Pending);
        Assert.HasCount(0, _funding.Requests);
    }

    [TestMethod]
    public async Task GetOverviewAsync_ListsAtMostTwentyPendingRecordsEarliestDueFirst_ButSummarizesEverything()
    {
        var service = CreateService();
        for (var index = 0; index < RadarRecordService.RecentLimit + 5; index++)
            await service.RecordAsync([RadarTestData.FundingSpread($"COIN{index}", 36.5m)], CreatedAt + TimeSpan.FromMinutes(index));

        var overview = await service.GetOverviewAsync(CreatedAt);

        Assert.HasCount(RadarRecordService.RecentLimit, overview.Pending);
        Assert.AreEqual("COIN0", overview.Pending[0].Symbol, "最先到期的在前：最早记下的窗口最先走完");
        Assert.AreEqual("COIN19", overview.Pending[^1].Symbol);
        Assert.IsEmpty(overview.Evaluated);
        Assert.AreEqual(25, overview.Summary.Total, "汇总覆盖全部记录，不只是展示的 20 条");
        Assert.AreEqual(25, overview.Summary.Pending, "待评估总数取汇总，不取列表长度");
    }

    [TestMethod]
    public async Task GetOverviewAsync_EvaluatedRecordsAreNotCrowdedOutByNewerPendingOnes()
    {
        // 7 天内的新记录常多于一张卡的容量：最早的 3 条窗口刚走完，后面 22 条还在等
        var service = CreateService();
        for (var index = 0; index < RadarRecordService.RecentLimit + 5; index++)
        {
            await service.RecordAsync([RadarTestData.FundingSpread($"COIN{index}", 36.5m)], CreatedAt + TimeSpan.FromMinutes(index));
            _funding.Add("Hyperliquid", $"COIN{index}", EveryEightHours(3, 0.0004m));
            _funding.Add("Binance", $"COIN{index}USDT", EveryEightHours(3, 0.0001m));
        }

        var overview = await service.GetOverviewAsync(CreatedAt + Window + TimeSpan.FromMinutes(2));

        CollectionAssert.AreEqual(new[] { "COIN2", "COIN1", "COIN0" }, overview.Evaluated.Select(record => record.Symbol).ToArray(), "已评估的按窗口结束时间新到旧");
        Assert.HasCount(RadarRecordService.RecentLimit, overview.Pending);
        Assert.AreEqual("COIN3", overview.Pending[0].Symbol, "待评估里最先到期的在前");
        Assert.AreEqual(3, overview.Summary.Settled);
        Assert.AreEqual(22, overview.Summary.Pending);
        Assert.AreEqual(3, overview.NewlyEvaluated);
    }

    [TestMethod]
    public async Task GetOverviewAsync_NewlyEvaluatedCountsOnlyTheRecordsThisCallEvaluated()
    {
        var service = CreateService();
        await service.RecordAsync([Btc()], CreatedAt);
        await service.RecordAsync([RadarTestData.FundingSpread("ETH", 36.5m)], CreatedAt + TimeSpan.FromDays(1));
        _funding.Add("Hyperliquid", "BTC", EveryEightHours(3, 0.0004m));
        _funding.Add("Binance", "BTCUSDT", EveryEightHours(3, 0.0001m));

        var beforeAnyWindowEnds = await service.GetOverviewAsync(CreatedAt + TimeSpan.FromDays(2));
        var firstWindowEnded = await service.GetOverviewAsync(CreatedAt + Window);
        var sameMoment = await service.GetOverviewAsync(CreatedAt + Window);
        var secondWindowEnded = await service.GetOverviewAsync(CreatedAt + TimeSpan.FromDays(1) + Window);

        Assert.AreEqual(0, beforeAnyWindowEnds.NewlyEvaluated, "没有窗口走完，这次刷新什么也没评估");
        Assert.AreEqual(1, firstWindowEnded.NewlyEvaluated);
        Assert.AreEqual(0, sameMoment.NewlyEvaluated, "已落库的评估不会在下一次刷新里重复计入");
        Assert.AreEqual(1, secondWindowEnded.NewlyEvaluated, "ETH 没有任何已结算费率，评估为无数据，同样算新评估");
        Assert.AreEqual(RadarRecordStatus.NoData, secondWindowEnded.Evaluated[0].Status);
    }

    [TestMethod]
    public async Task GetOverviewAsync_WithoutRecords_IsEmptyNotAnError()
    {
        var overview = await CreateService().GetOverviewAsync(CreatedAt);

        Assert.AreEqual(0, overview.Summary.Total);
        Assert.IsEmpty(overview.Evaluated);
        Assert.IsEmpty(overview.Pending);
        Assert.AreEqual(0, overview.NewlyEvaluated);
        Assert.AreEqual(0, overview.EvaluationFailures);
    }
}
