using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using MarketAssistant.Services.Trading;
using MarketAssistant.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static TestMarketAssistant.Application.TrackRecordHarness;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利雷达「战绩」分段的状态映射：只有雷达记录的页面是 Ready、窗口走完才取数评估、
/// 单条取数失败只让记录保持待评估、整块读取失败与「还没有记录」严格区分。
/// 这个页面与分析师信号检验是两套口径、两套存储，各自独立成页，互不引用。
/// </summary>
[TestClass]
public sealed class RadarRecordPageViewModelTest
{
    private TrackRecordHarness _harness = null!;

    [TestInitialize]
    public void Setup() => _harness = new TrackRecordHarness();

    [TestCleanup]
    public void Cleanup() => _harness.Dispose();

    /// <summary>构造时页面会自行发起首次加载；等它落定后再断言，避免与测试里的显式刷新交错。</summary>
    private async Task<RadarRecordPageViewModel> CreateAsync()
    {
        var viewModel = new RadarRecordPageViewModel(_harness.RadarRecords, NullLogger<RadarRecordPageViewModel>.Instance);
        Assert.IsTrue(
            await TestWait.WaitUntilAsync(() => viewModel.State is not (LoadState.Idle or LoadState.Loading), TimeSpan.FromSeconds(10)),
            "页面首次加载没有落定");

        return viewModel;
    }

    /// <summary>很久以前记录的机会：评估窗口早已走完，打开页面时会被评估。</summary>
    private static readonly DateTimeOffset LongAgo = new(Day0.AddHours(8));

    private async Task RecordRadarAsync(DateTimeOffset createdAt) =>
        await _harness.RadarRecords.RecordAsync([RadarTestData.FundingSpread("BTC", 36.5m)], createdAt);

    private void SeedRadarFunding()
    {
        _harness.RadarFunding.Add(
            "Hyperliquid", "BTC", [.. Enumerable.Range(1, 3).Select(index => new SettledFunding(LongAgo.AddHours(8 * index), 0.0004m))]);
        _harness.RadarFunding.Add(
            "Binance", "BTCUSDT", [.. Enumerable.Range(1, 3).Select(index => new SettledFunding(LongAgo.AddHours(8 * index), 0.0001m))]);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithoutRecords_ShouldBeEmptyNotFailed()
    {
        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Empty, viewModel.State);
        Assert.AreEqual(LoadState.Empty, viewModel.OverlayState);
        Assert.IsFalse(viewModel.ShowContent);
        Assert.IsFalse(viewModel.HasEvaluationFailures);
        Assert.IsNull(viewModel.Summary);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithOnlyPendingRadarRecords_ShouldBeReadyAndShowThemAsWaiting()
    {
        await RecordRadarAsync(DateTimeOffset.UtcNow.AddHours(-1));

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State, "只有雷达记录时也不是空态");
        Assert.IsTrue(viewModel.ShowContent);
        Assert.AreEqual(1, viewModel.Summary!.Pending);
        var row = viewModel.PendingRows.Single();
        Assert.AreEqual("待评估", row.StatusText);
        Assert.Contains("已过 0.0 / 7 天", row.ProgressText);
        Assert.AreEqual(100.0 / 168, row.ProgressPercent, 0.05, "刚记下 1 小时：7 天窗口走了 1/168");
        Assert.IsEmpty(viewModel.EvaluatedRows);
        Assert.HasCount(0, _harness.RadarFunding.Requests, "窗口没走完不取数");
        Assert.Contains("最早到期", viewModel.EarliestDueText);
        Assert.Contains("还有 6 天", viewModel.EarliestDueText);
        Assert.Contains("本次新评估 0 条", viewModel.LastRefreshText);
        Assert.AreEqual("待评估（1 条，最先到期的在前）", viewModel.PendingHeader);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithWindowEndedRadarRecord_ShouldEvaluateOnOpenAndShowExpectedBesideRealized()
    {
        await RecordRadarAsync(LongAgo);
        SeedRadarFunding();

        var viewModel = await CreateAsync();

        var row = viewModel.EvaluatedRows.Single();
        Assert.IsEmpty(viewModel.PendingRows);
        Assert.IsFalse(viewModel.HasEarliestDue, "没有待评估记录就没有最早到期");
        Assert.Contains("本次新评估 1 条", viewModel.LastRefreshText);
        Assert.AreEqual("BTC · 跨所费率差 · 空 Hyperliquid / 多 Binance", row.Title);
        Assert.IsTrue(row.CoversCost, "9 bps 外推到 30 天是 38.6 bps，盖过 30 bps 的一次性成本");
        Assert.AreEqual("覆盖成本", row.StatusText);
        Assert.Contains("+70.0 bps", row.ExpectedText);
        Assert.Contains("实际 +9.0 bps", row.ActualText);
        Assert.Contains("兑现率 13%", row.ActualText);
        Assert.Contains("外推 30 天 +38.6 bps", row.ActualText);
        Assert.AreEqual(1, viewModel.Summary!.Settled);
        Assert.AreEqual("1/30", viewModel.Summary.HeadlineText, "不足 30 条只显示条数");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WhenRadarEvaluationFetchFails_ShouldStayReadyAndExplainWhyRecordsStayPending()
    {
        await RecordRadarAsync(LongAgo);
        _harness.RadarFunding.FailingVenues.Add("Hyperliquid");

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Ready, viewModel.State);
        Assert.IsTrue(viewModel.HasEvaluationFailures);
        Assert.Contains("1 条", viewModel.EvaluationFailureText);
        var row = viewModel.PendingRows.Single();
        Assert.AreEqual("待评估", row.StatusText, "取数失败只让记录保持待评估，不是整块读取失败");
        Assert.AreEqual(100, row.ProgressPercent, "窗口早已走完，进度条满格");
        Assert.Contains("取已结算资金费失败", row.ProgressText);
        Assert.IsEmpty(viewModel.EvaluatedRows);
        Assert.Contains("已到期", viewModel.EarliestDueText);
        Assert.Contains("本次新评估 0 条", viewModel.LastRefreshText, "失败的不算新评估");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Refresh_WhileLoading_ShouldShowRefreshingAndThenReportWhatItEvaluated()
    {
        var viewModel = await CreateAsync();
        Assert.AreEqual("刷新", viewModel.RefreshText);
        await RecordRadarAsync(LongAgo);
        SeedRadarFunding();
        var gate = _harness.RadarFunding.Hold("Hyperliquid");

        var refresh = viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.IsTrue(
            await TestWait.WaitUntilAsync(() => _harness.RadarFunding.Requests.Count >= 2, TimeSpan.FromSeconds(5)),
            "评估已向两个场所发出取数");
        Assert.AreEqual("刷新中…", viewModel.RefreshText);
        Assert.IsFalse(viewModel.RefreshCommand.CanExecute(null), "刷新进行中不能再点一次");
        gate.SetResult();
        await refresh;

        Assert.AreEqual("刷新", viewModel.RefreshText);
        Assert.Contains("上次刷新 ", viewModel.LastRefreshText);
        Assert.Contains("本次新评估 1 条", viewModel.LastRefreshText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Refresh_WhenNothingNewIsDue_ShouldSayNothingWasNewlyEvaluated()
    {
        await RecordRadarAsync(LongAgo);
        SeedRadarFunding();
        var viewModel = await CreateAsync();
        Assert.Contains("本次新评估 1 条", viewModel.LastRefreshText);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Contains("本次新评估 0 条", viewModel.LastRefreshText, "已评估的不会重复取数，这次刷新确实没有新结果");
        Assert.HasCount(2, _harness.RadarFunding.Requests);
        Assert.AreEqual(1, viewModel.EvaluatedRows.Count);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WithMoreRecordsThanACardHolds_ShouldKeepEvaluatedOnesVisibleAndNameTheTotals()
    {
        // 3 条窗口早已走完，22 条刚记下：混排时最近的 20 条全是待评估，已评估的会一条都看不到
        for (var index = 0; index < 3; index++)
        {
            await _harness.RadarRecords.RecordAsync([RadarTestData.FundingSpread($"OLD{index}", 36.5m)], LongAgo.AddMinutes(index));
            _harness.RadarFunding.Add(
                "Hyperliquid", $"OLD{index}", [.. Enumerable.Range(1, 3).Select(step => new SettledFunding(LongAgo.AddHours(8 * step), 0.0004m))]);
            _harness.RadarFunding.Add(
                "Binance", $"OLD{index}USDT", [.. Enumerable.Range(1, 3).Select(step => new SettledFunding(LongAgo.AddHours(8 * step), 0.0001m))]);
        }

        for (var index = 0; index < 22; index++)
            await _harness.RadarRecords.RecordAsync([RadarTestData.FundingSpread($"NEW{index}", 36.5m)], DateTimeOffset.UtcNow.AddHours(-1));

        var viewModel = await CreateAsync();

        Assert.HasCount(3, viewModel.EvaluatedRows);
        Assert.HasCount(RadarRecordService.RecentLimit, viewModel.PendingRows);
        Assert.AreEqual("已评估（3 条，最近的在前）", viewModel.EvaluatedHeader);
        Assert.AreEqual($"待评估（22 条，最先到期的在前，列出 {RadarRecordService.RecentLimit} 条）", viewModel.PendingHeader);
        Assert.IsTrue(viewModel.HasEvaluatedRows);
        Assert.IsTrue(viewModel.HasPendingRows);
        Assert.AreEqual(25, viewModel.Summary!.Total);
        Assert.Contains("本次新评估 3 条", viewModel.LastRefreshText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Load_WhenRadarRecordsCannotBeRead_ShouldBeFailedNotEmpty()
    {
        await RecordRadarAsync(DateTimeOffset.UtcNow);
        await using (var connection = new SqliteConnection($"Data Source={_harness.RadarPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE radar_opportunities";
            await command.ExecuteNonQueryAsync();
        }

        var viewModel = await CreateAsync();

        Assert.AreEqual(LoadState.Failed, viewModel.State, "读取失败不能被当成“还没有记录”");
        Assert.IsFalse(viewModel.ShowContent);
        Assert.IsNull(viewModel.Summary);
    }

    private static RadarRecord RadarRecordOf(RadarRecordStatus status, decimal? realizedGrossBps = null) =>
        new(
            1,
            "FundingSpread:BTC:空 Hyperliquid / 多 Binance",
            ArbitrageKind.FundingSpread,
            "BTC",
            "空 Hyperliquid / 多 Binance",
            new OpportunityLeg("Hyperliquid", "BTC"),
            new OpportunityLeg("Binance", "BTCUSDT"),
            70m,
            30m,
            LongAgo,
            status,
            realizedGrossBps,
            status == RadarRecordStatus.Settled ? 3 : null);

    /// <summary>窗口走完之后的某个时刻；只关心评估结论的行用例都取它。</summary>
    private static readonly DateTimeOffset AfterTheWindow = LongAgo.AddDays(8);

    private static RadarRecordRow RadarRow(RadarRecordStatus status, decimal? realizedGrossBps = null, DateTimeOffset? now = null) =>
        new(RadarRecordOf(status, realizedGrossBps), now ?? AfterTheWindow);

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_Pending_ShouldNotImplyAnyOutcome()
    {
        var row = RadarRow(RadarRecordStatus.Pending);

        Assert.AreEqual("待评估", row.StatusText);
        Assert.IsFalse(row.CoversCost);
        Assert.IsFalse(row.IsWarning, "还没评估，既不是覆盖成本也不是毛收益为负");
        Assert.Contains("尚未评估", row.ActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_Pending_ShouldShowHowFarTheWindowHasRun()
    {
        var row = RadarRow(RadarRecordStatus.Pending, now: LongAgo.AddDays(3.1));

        Assert.AreEqual(3.1 / 7 * 100, row.ProgressPercent, 0.001);
        Assert.Contains("已过 3.1 / 7 天", row.ProgressText);
        Assert.Contains($"预计 {LongAgo.AddDays(7).ToLocalTime():MM-dd HH:mm} 评估", row.ProgressText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_PendingPastTheWindow_ShouldFillTheBarAndSayTheFetchFailed()
    {
        var row = RadarRow(RadarRecordStatus.Pending);

        Assert.AreEqual(100, row.ProgressPercent, "窗口走完之后进度不会超过满格");
        Assert.Contains("取已结算资金费失败", row.ProgressText);
        Assert.IsFalse(row.IsWarning, "取数失败只是待重试，不是毛收益为负也不是无数据");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_SettledBelowZero_ShouldBeGrossNegativeWithSignedRealization()
    {
        var row = RadarRow(RadarRecordStatus.Settled, realizedGrossBps: -5m);

        Assert.AreEqual("毛收益为负", row.StatusText);
        Assert.IsFalse(row.CoversCost);
        Assert.IsTrue(row.IsWarning);
        Assert.Contains("实际 -5.0 bps", row.ActualText);
        Assert.Contains("兑现率 -7%", row.ActualText);
        Assert.Contains("外推 30 天 -21.4 bps", row.ActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_SettledPositiveButBelowTheCost_ShouldNotClaimToCoverIt()
    {
        var row = RadarRow(RadarRecordStatus.Settled, realizedGrossBps: 5m);

        Assert.AreEqual("毛收益为正", row.StatusText, "费率方向站住了，但外推 21.4 bps 付不起 30 bps 的成本");
        Assert.IsFalse(row.CoversCost);
        Assert.IsFalse(row.IsWarning);
        Assert.Contains("外推 30 天 +21.4 bps", row.ActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_NoData_ShouldSayItIsExcludedFromBothRates()
    {
        var row = RadarRow(RadarRecordStatus.NoData);

        Assert.AreEqual("无数据", row.StatusText);
        Assert.IsTrue(row.IsWarning);
        Assert.Contains("不计入毛收益为正率与覆盖成本率", row.ActualText);
        Assert.Contains("合约可能已下线", row.ActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_NoDataBecauseAVenueLeftTheComparison_ShouldSaySoInsteadOfBlamingTheContract()
    {
        var record = RadarRecordOf(RadarRecordStatus.NoData) with { PayLeg = new OpportunityLeg("Bybit", "BTCUSDT") };

        var row = new RadarRecordRow(record, AfterTheWindow);

        Assert.Contains("已不在比较范围", row.ActualText);
        Assert.DoesNotContain("合约可能已下线", row.ActualText);
        Assert.Contains("不计入毛收益为正率与覆盖成本率", row.ActualText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RadarRecordRow_AgreesWithTheSummaryOnWhatCountsAsCovered()
    {
        RadarRecord[] records =
        [
            RadarRecordOf(RadarRecordStatus.Settled, realizedGrossBps: -5m),
            RadarRecordOf(RadarRecordStatus.Settled, realizedGrossBps: 5m),
            RadarRecordOf(RadarRecordStatus.Settled, realizedGrossBps: 9m),
            RadarRecordOf(RadarRecordStatus.Pending),
            RadarRecordOf(RadarRecordStatus.NoData)
        ];

        var summary = RadarRecordStatistics.Summarize(records);
        var rows = records.Select(record => new RadarRecordRow(record, AfterTheWindow)).ToList();

        Assert.AreEqual(rows.Count(row => row.CoversCost), summary.CostCovered, "行标签与汇总取自同一处判定，不会各算各的");
    }
}
