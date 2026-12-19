using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Prediction;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 预测市场决策记录服务的单元测试：真实 SQLite（临时目录）+ 假的预测市场数据源。
/// 覆盖落库后跨实例读取、复查间隔内不取数、到期后核对一次并落库、取数失败保持待核对、
/// 没有唯一获胜方记为无获胜方、每批最多 20 个市场。口径见 docs/backtest-metrics.md §八。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PredictionRecordServiceTest
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan JustPastRecheck = PredictionRecordStatistics.RecheckInterval + TimeSpan.FromSeconds(1);

    private readonly TemporaryDirectory _directory = new();

    private readonly List<IReadOnlyList<PredictionMarketRef>> _requests = [];

    private Func<IReadOnlyList<PredictionMarketRef>, IReadOnlyList<PredictionResolution>> _responder =
        markets => [];

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    private PredictionRecordService CreateService(bool fetchFails = false)
    {
        var source = new Mock<IPredictionMarketSource>();
        var setup = source.Setup(market => market.GetResolutionsAsync(
            It.IsAny<IReadOnlyList<PredictionMarketRef>>(), It.IsAny<CancellationToken>()));
        if (fetchFails)
        {
            setup.ThrowsAsync(new InvalidOperationException("结算接口不可用"));
        }
        else
        {
            setup.ReturnsAsync((IReadOnlyList<PredictionMarketRef> markets, CancellationToken _) =>
            {
                _requests.Add(markets);
                return new PredictionResult<IReadOnlyList<PredictionResolution>> { Data = _responder(markets) };
            });
        }

        return new PredictionRecordService(
            NullLogger<PredictionRecordService>.Instance,
            source.Object,
            Path.Combine(_directory.Path, "market.db"));
    }

    private static PredictionDecisionEntry Entry(string marketId, PredictionRecordSource source = PredictionRecordSource.Analysis) =>
        new(
            source,
            "770451",
            "fed-decision",
            "Fed Decision in January?",
            marketId,
            "Will the Fed cut rates?",
            0,
            "Yes",
            "token-" + marketId,
            0.5m,
            0.7m,
            0.2m,
            PredictionVerdict.Undervalued,
            60f,
            "研究性建议，不构成投资建议。",
            "Test",
            "test-model");

    private static PredictionResolution Resolved(string marketId, params long[] payouts) => new()
    {
        MarketId = marketId,
        Status = "resolved",
        ResolvedAt = CreatedAt.AddDays(3),
        Outcomes = [.. payouts.Select((payout, index) => new PredictionOutcomeResolution
        {
            OutcomeIndex = index,
            IsWinner = payout == 1_000_000,
            PayoutPerShare = payout / 1_000_000m
        })]
    };

    [TestMethod]
    public async Task RecordAsync_PersistsAcrossInstances_AndDoesNotQueryBeforeTheRecheckInterval()
    {
        var service = CreateService();
        var sameInstantAtPlusEight = new DateTimeOffset(2026, 3, 1, 16, 0, 0, TimeSpan.FromHours(8));

        await service.RecordAsync([Entry("0xa")], sameInstantAtPlusEight);
        var summary = await CreateService().GetSummaryAsync(CreatedAt + PredictionRecordStatistics.RecheckInterval - TimeSpan.FromSeconds(1));

        Assert.AreEqual(1, summary.Total);
        Assert.AreEqual(1, summary.Pending);
        Assert.IsEmpty(_requests, "距上次核对不足复查间隔，不重复请求");
    }

    [TestMethod]
    public async Task GetSummaryAsync_AfterTheRecheckInterval_ResolvesTheRecordOnce()
    {
        var service = CreateService();
        _responder = markets => [Resolved(markets[0].MarketId, 1_000_000, 0)];
        await service.RecordAsync([Entry("0xa")], CreatedAt);

        var summary = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck);
        var again = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck + TimeSpan.FromHours(1));

        var request = Assert.ContainsSingle(_requests);
        Assert.AreEqual("0xa", request[0].MarketId);
        Assert.AreEqual(0, summary.Pending);
        Assert.AreEqual(1, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(1, summary.OutcomeAnalysis.Scored);
        Assert.AreEqual(1, summary.OutcomeAnalysis.Hits, "结论为低估，结算 Yes 获胜");
        Assert.AreEqual(summary.OutcomeAnalysis.Resolved, again.OutcomeAnalysis.Resolved, "已结算的记录不再核对");
    }

    [TestMethod]
    public async Task GetSummaryAsync_FetchFailure_KeepsTheRecordPendingAndRetriesLater()
    {
        var service = CreateService();
        _responder = markets => [Resolved(markets[0].MarketId, 1_000_000, 0)];
        await service.RecordAsync([Entry("0xa")], CreatedAt);

        var failed = await CreateService(fetchFails: true).GetSummaryAsync(CreatedAt + JustPastRecheck);
        var recovered = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck + TimeSpan.FromMinutes(1));

        Assert.AreEqual(1, failed.Pending, "取数失败不能被当成「没有数据」或「已结算」");
        Assert.AreEqual(1, recovered.OutcomeAnalysis.Resolved, "失败不推进核对时刻，下次打开页面会重试");
        Assert.HasCount(1, _requests);
    }

    [TestMethod]
    public async Task GetSummaryAsync_ResolvedWithoutASingleWinner_IsNoWinnerAndIsNotScored()
    {
        var service = CreateService();
        _responder = markets => [Resolved(markets[0].MarketId, 500_000, 500_000)];
        await service.RecordAsync([Entry("0xa")], CreatedAt);

        var summary = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck);
        await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck + TimeSpan.FromHours(7));

        Assert.AreEqual(1, summary.NoWinner);
        Assert.AreEqual(0, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(0, summary.OutcomeAnalysis.Scored);
        Assert.HasCount(1, _requests, "没有唯一获胜方是终态，不再核对");
    }

    [TestMethod]
    public async Task GetSummaryAsync_UnresolvedMarket_StaysPendingAndIsCheckedAgainAfterTheInterval()
    {
        var service = CreateService();
        _responder = markets => [new PredictionResolution { MarketId = markets[0].MarketId, Status = "REGISTERED" }];
        await service.RecordAsync([Entry("0xa")], CreatedAt);
        var firstCheck = CreatedAt + JustPastRecheck;

        var summary = await service.GetSummaryAsync(firstCheck);
        await CreateService().GetSummaryAsync(firstCheck + PredictionRecordStatistics.RecheckInterval - TimeSpan.FromSeconds(1));
        var secondCheck = firstCheck + JustPastRecheck;
        await CreateService().GetSummaryAsync(secondCheck);

        Assert.AreEqual(1, summary.Pending);
        Assert.HasCount(2, _requests, "间隔内不重复请求；每过一个复查间隔再查一次");

        _responder = markets => [Resolved(markets[0].MarketId, 1_000_000, 0)];
        var settled = await CreateService().GetSummaryAsync(secondCheck + JustPastRecheck);

        Assert.AreEqual(1, settled.OutcomeAnalysis.Resolved, "仍未结算的记录，下一次到期核对时能拿到结算结果");
        Assert.HasCount(3, _requests);
    }

    [TestMethod]
    public async Task GetSummaryAsync_MoreThanTwentyMarkets_IsSplitIntoBatches()
    {
        var service = CreateService();
        var marketIds = Enumerable.Range(0, 25).Select(index => $"0x{index:x}").ToArray();
        _responder = markets => [.. markets.Select(market => Resolved(market.MarketId, 0, 1_000_000))];
        await service.RecordAsync(
            [.. marketIds.Select(id => Entry(id))],
            CreatedAt);

        var summary = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck);

        Assert.HasCount(2, _requests);
        Assert.HasCount(PredictionRecordService.MarketsPerRequest, _requests[0]);
        Assert.HasCount(5, _requests[1]);
        Assert.AreEqual(25, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(0, summary.OutcomeAnalysis.Hits, "结论为低估而结算 No 获胜，25 条全部未命中");
    }

    [TestMethod]
    public async Task GetSummaryAsync_MarketMissingFromTheResponse_StaysPending()
    {
        var service = CreateService();
        await service.RecordAsync([Entry("0xa")], CreatedAt);

        var summary = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck);

        Assert.AreEqual(1, summary.Pending, "接口没有返回该市场时保持待核对，不臆断为已结算");
        Assert.HasCount(1, _requests);
    }

    [TestMethod]
    public async Task RecordAsync_ScanEntries_AreScoredUnderEventScan()
    {
        var service = CreateService();
        _responder = markets => [Resolved(markets[0].MarketId, 1_000_000, 0)];
        await service.RecordAsync([Entry("0xa", PredictionRecordSource.Scan)], CreatedAt);

        var summary = await CreateService().GetSummaryAsync(CreatedAt + JustPastRecheck);

        Assert.AreEqual(0, summary.OutcomeAnalysis.Resolved);
        Assert.AreEqual(1, summary.EventScan.Resolved);
        Assert.AreEqual(1, summary.EventScan.Hits);
    }
}
