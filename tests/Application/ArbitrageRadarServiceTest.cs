using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;
using static TestMarketAssistant.Application.RadarTestData;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利雷达后台服务的单元测试：默认关闭不扫描、告警按边沿触发、数据来源故障不误判为条件解除、告警失败逐条隔离，
/// 以及越过阈值的资金费类机会记入雷达机会战绩（不依赖告警开关、记录失败不影响扫描）。
/// 扫描器用固定快照替身，告警中心只记录上报，战绩库是临时目录里的真实 SQLite。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ArbitrageRadarServiceTest
{
    // 毛年化 30%：净年化 26.35%，高于默认阈值 10%
    private const decimal QualifyingGrossAnnualizedPercent = 30m;

    // 毛年化 12%：净值为正但净年化只有 8.35%，低于默认阈值 10%
    private const decimal BelowThresholdGrossAnnualizedPercent = 12m;

    private sealed class FakeScanner : IArbitrageRadarScanner
    {
        public RadarSnapshot? Result { get; set; }

        public Exception? Failure { get; set; }

        public int Calls { get; private set; }

        public ArbitrageRadarSetting? LastSettings { get; private set; }

        public Task<RadarSnapshot> ScanAsync(ArbitrageRadarSetting settings, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastSettings = settings;
            return Failure is null ? Task.FromResult(Result!) : Task.FromException<RadarSnapshot>(Failure);
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly TemporaryDirectory _directory = new();

        /// <param name="brokenRecordStore">战绩库路径指向一个目录，任何读写都会失败，用来验证记录失败不拖累扫描。</param>
        public Harness(bool enabled = false, bool brokenRecordStore = false)
        {
            Setting.ArbitrageRadar.Enabled = enabled;

            var settingService = new Mock<IUserSettingService>();
            settingService.SetupGet(service => service.CurrentSetting).Returns(Setting);

            var alertCenter = new Mock<IAlertCenterService>();
            alertCenter.Setup(center => center.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
                .Callback<AlertEvent, CancellationToken>((alert, _) =>
                {
                    if (FailWhen?.Invoke(alert) == true)
                        throw new InvalidOperationException("告警中心不可用");
                    Raised.Add(alert);
                })
                .Returns(Task.CompletedTask);

            Records = new RadarRecordService(
                NullLogger<RadarRecordService>.Instance,
                new FakeSettledFundingSource(),
                brokenRecordStore ? _directory.Path : Path.Combine(_directory.Path, "market.db"));

            Service = new ArbitrageRadarService(
                Scanner, settingService.Object, alertCenter.Object, Records, NullLogger<ArbitrageRadarService>.Instance);
        }

        public UserSetting Setting { get; } = new();

        public FakeScanner Scanner { get; } = new();

        public List<AlertEvent> Raised { get; } = [];

        public Func<AlertEvent, bool>? FailWhen { get; set; }

        public RadarRecordService Records { get; }

        public ArbitrageRadarService Service { get; }

        public Task ScanAsync() => Service.ScanIfEnabledAsync(CancellationToken.None);

        /// <summary>读出已记录的机会；记录时刻就是现在，评估窗口都没走完，不会触发取数。</summary>
        public Task<RadarRecordOverview> RecordedAsync() => Records.GetOverviewAsync(DateTimeOffset.UtcNow);

        public void Dispose()
        {
            Service.Dispose();
            _directory.Dispose();
        }
    }

    private static StablecoinStatus Stablecoin(string symbol, decimal priceUsd, bool depegged) =>
        new(symbol, symbol + " coin", priceUsd, (priceUsd - 1m) * 100m, depegged, null, 6_000_000_000m);

    private static RadarSnapshot Snapshot(
        IReadOnlyList<ArbitrageOpportunity>? opportunities = null,
        IReadOnlyList<StablecoinStatus>? stablecoins = null,
        IReadOnlyList<RadarSourceStatus>? sources = null) =>
        new()
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Symbols = ["BTC", "ETH"],
            Opportunities = opportunities ?? [],
            Stablecoins = stablecoins ?? [],
            Sources = sources ?? [new RadarSourceStatus("Binance 合约", null), new RadarSourceStatus("Hyperliquid", null)]
        };

    private static readonly RadarSnapshot OneQualifying = Snapshot([FundingSpread("BTC", QualifyingGrossAnnualizedPercent)]);

    private static readonly RadarSnapshot OneBelowThreshold = Snapshot([FundingSpread("BTC", BelowThresholdGrossAnnualizedPercent)]);

    [TestMethod]
    public async Task ScanIfEnabledAsync_RadarOffByDefault_NeverTouchesScannerOrAlerts()
    {
        using var harness = new Harness();
        harness.Scanner.Result = OneQualifying;

        await harness.ScanAsync();

        Assert.IsFalse(harness.Setting.ArbitrageRadar.Enabled);
        Assert.AreEqual(0, harness.Scanner.Calls, "默认关闭：不扫描就不会有任何后台请求");
        Assert.IsNull(harness.Service.Latest);
        Assert.HasCount(0, harness.Raised);
    }

    [TestMethod]
    public async Task ScanIfEnabledAsync_Enabled_PublishesSnapshotAndRaisesInfoAlertOnlyForOpportunitiesAboveThreshold()
    {
        using var harness = new Harness(enabled: true);
        var snapshot = Snapshot([FundingSpread("BTC", QualifyingGrossAnnualizedPercent), FundingSpread("ETH", BelowThresholdGrossAnnualizedPercent)]);
        harness.Scanner.Result = snapshot;
        RadarSnapshot? published = null;
        harness.Service.SnapshotUpdated += value => published = value;

        await harness.ScanAsync();

        Assert.AreSame(snapshot, harness.Service.Latest);
        Assert.AreSame(snapshot, published);
        var alert = harness.Raised.Single();
        Assert.AreEqual(AlertLevel.Info, alert.Level);
        Assert.AreEqual(AlertSource.Opportunity, alert.Source);
        Assert.AreEqual(MarketType.Crypto, alert.MarketType);
        Assert.AreEqual("BTCUSDT", alert.Symbol);
        Assert.AreEqual("跨所费率差：BTC（空 Hyperliquid / 多 Binance）", alert.Title);
        Assert.AreEqual(AlertTradingImpact.None, alert.TradingImpact, "雷达告警只是观察，不能联动交易门");
        Assert.Contains("粗估", alert.Content);
        Assert.Contains("雷达不会下单", alert.Content);
        Assert.Contains("数据来源：Binance、Hyperliquid", alert.Content);
    }

    [TestMethod]
    public async Task Alerts_AreEdgeTriggered_NotRepeatedWhileConditionHolds_AndRearmedAfterItClears()
    {
        using var harness = new Harness(enabled: true);

        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();
        await harness.ScanAsync();
        Assert.HasCount(1, harness.Raised, "持续满足期间不重复上报");

        harness.Scanner.Result = OneBelowThreshold;
        await harness.ScanAsync();
        Assert.HasCount(1, harness.Raised, "条件解除本身不上报");

        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();
        Assert.HasCount(2, harness.Raised, "解除后再次满足，重新上报一次");
    }

    [TestMethod]
    public async Task OpportunityMissingBecauseOfSourceOutage_DoesNotRearmTheAlert()
    {
        using var harness = new Harness(enabled: true);
        var outage = Snapshot(sources: [new RadarSourceStatus("Binance 合约", null), new RadarSourceStatus("Hyperliquid", "10/10 个币种请求失败")]);

        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();
        harness.Scanner.Result = outage;
        await harness.ScanAsync();
        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();

        Assert.HasCount(1, harness.Raised, "来源故障时机会从快照里消失不是条件解除，恢复后不能重复上报");
    }

    [TestMethod]
    public async Task OpportunityMissingWithAllSourcesHealthy_CountsAsCleared_AndRearms()
    {
        using var harness = new Harness(enabled: true);

        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();
        harness.Scanner.Result = Snapshot();
        await harness.ScanAsync();
        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();

        Assert.HasCount(2, harness.Raised, "所有来源正常而机会消失，说明条件确实解除");
    }

    [TestMethod]
    public async Task AlertsDisabled_RaisesNothing_AndForgetsFiringStateSoReEnablingReportsAgain()
    {
        using var harness = new Harness(enabled: true);
        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();
        Assert.HasCount(1, harness.Raised);

        harness.Setting.ArbitrageRadar.AlertsEnabled = false;
        await harness.ScanAsync();
        Assert.HasCount(1, harness.Raised, "关闭告警后不再上报");
        Assert.IsNotNull(harness.Service.Latest, "关闭告警后雷达页仍能看到机会");

        harness.Setting.ArbitrageRadar.AlertsEnabled = true;
        await harness.ScanAsync();
        Assert.HasCount(2, harness.Raised, "重新打开告警后，当前仍满足的机会重新上报一次");
    }

    [TestMethod]
    public async Task DepeggedStablecoin_RaisesWarningRiskAlert_WhileHealthyOnesDoNot()
    {
        using var harness = new Harness(enabled: true);
        harness.Scanner.Result = Snapshot(stablecoins: [Stablecoin("USDe", 0.9920m, depegged: true), Stablecoin("USDC", 0.9998m, depegged: false)]);

        await harness.ScanAsync();

        var alert = harness.Raised.Single();
        Assert.AreEqual(AlertLevel.Warning, alert.Level);
        Assert.AreEqual(AlertSource.Risk, alert.Source);
        Assert.AreEqual(MarketType.Crypto, alert.MarketType);
        Assert.AreEqual("USDe", alert.Symbol);
        Assert.AreEqual("稳定币脱锚：USDe", alert.Title);
        Assert.Contains("-0.80%", alert.Content);
        Assert.Contains("阈值 ±0.5%", alert.Content);
    }

    [TestMethod]
    public async Task OneFailedAlert_DoesNotBlockOthers_AndIsRetriedNextScan()
    {
        using var harness = new Harness(enabled: true);
        var failBtcOnce = true;
        harness.FailWhen = alert =>
        {
            if (alert.Symbol != "BTCUSDT" || !failBtcOnce)
                return false;
            failBtcOnce = false;
            return true;
        };
        harness.Scanner.Result = Snapshot([FundingSpread("BTC", QualifyingGrossAnnualizedPercent), FundingSpread("ETH", QualifyingGrossAnnualizedPercent)]);

        await harness.ScanAsync();
        Assert.AreSequenceEqual(["ETHUSDT"], harness.Raised.Select(alert => alert.Symbol).ToList(), "BTC 上报失败不影响 ETH");

        await harness.ScanAsync();
        Assert.AreSequenceEqual(["ETHUSDT", "BTCUSDT"], harness.Raised.Select(alert => alert.Symbol).ToList(), "失败的那条下一轮重试，已成功的不重复");

        await harness.ScanAsync();
        Assert.HasCount(2, harness.Raised);
    }

    [TestMethod]
    public async Task ScanFailure_PropagatesAndKeepsPreviousSnapshot()
    {
        using var harness = new Harness(enabled: true);
        harness.Scanner.Result = OneQualifying;
        await harness.ScanAsync();

        harness.Scanner.Failure = new HttpRequestException("网络不可达");
        await Assert.ThrowsExactlyAsync<HttpRequestException>(harness.ScanAsync);

        Assert.AreSame(OneQualifying, harness.Service.Latest, "扫描失败不能把最近的有效快照清空");
        Assert.HasCount(1, harness.Raised);
    }

    [TestMethod]
    public async Task RefreshAsync_ScansEvenWhenRadarIsOff_AndHandsTheScannerACopyOfTheSettings()
    {
        using var harness = new Harness();
        harness.Setting.ArbitrageRadar.CapitalUsd = 25_000m;
        harness.Scanner.Result = OneBelowThreshold;

        var snapshot = await harness.Service.RefreshAsync();

        Assert.AreSame(OneBelowThreshold, snapshot);
        Assert.AreEqual(1, harness.Scanner.Calls, "手动“立即扫描”是用户的显式操作，不受后台开关限制");
        Assert.AreEqual(25_000m, harness.Scanner.LastSettings!.CapitalUsd);
        Assert.AreNotSame(harness.Setting.ArbitrageRadar, harness.Scanner.LastSettings, "扫描期间用户改设置不能影响进行中的这一次扫描");
    }

    [TestMethod]
    public void BuildAlerts_CexDex_UsesNetBpsThreshold_AndNegativeNetNeverFires()
    {
        var snapshot = Snapshot([
            CexDex("PEPE", dexPrice: 101.5m, poolLiquidityUsd: 20_000_000m), // 毛 150 − 成本 55 = 净 95 bps
            CexDex("WIF", dexPrice: 101m, poolLiquidityUsd: 2_000_000m),     // 毛 100 − 成本 145 = 净 −45 bps
            CexDex("BONK", dexPrice: 100.6m, poolLiquidityUsd: 20_000_000m)  // 毛 60 − 成本 55 = 净 5 bps，为正但低于默认阈值 20 bps
        ]);

        var alerts = ArbitrageRadarService.BuildAlerts(snapshot, new ArbitrageRadarSetting());

        Assert.AreSequenceEqual([true, false, false], alerts.Select(item => item.Satisfied).ToList());
        Assert.AreEqual("CEX-DEX 价差：PEPE（买 Binance / 卖 ethereum DEX）", alerts[0].Alert.Title);
    }

    [TestMethod]
    public void BuildAlerts_TitleHasNoNumbers_SoTheDedupeKeyStaysStableAcrossScans()
    {
        var settings = new ArbitrageRadarSetting();

        var first = ArbitrageRadarService.BuildAlerts(Snapshot([FundingSpread("BTC", 30m)]), settings).Single().Alert;
        var second = ArbitrageRadarService.BuildAlerts(Snapshot([FundingSpread("BTC", 45m)]), settings).Single().Alert;

        Assert.AreEqual(first.DedupeKey, second.DedupeKey, "告警中心按 DedupeKey 做 5 分钟合并，标题不能带随扫描变化的数字");
        Assert.AreNotEqual(first.Content, second.Content);
    }

    [TestMethod]
    public void MeetsThreshold_Funding_UsesNetAnnualizedPercent_AndNegativeNetNeverQualifies()
    {
        var defaults = new ArbitrageRadarSetting();
        var veryLowThreshold = new ArbitrageRadarSetting { MinNetAnnualizedPercent = -100m };

        Assert.IsTrue(ArbitrageRadarService.MeetsThreshold(FundingSpread("BTC", QualifyingGrossAnnualizedPercent), defaults));
        Assert.IsFalse(ArbitrageRadarService.MeetsThreshold(FundingSpread("BTC", BelowThresholdGrossAnnualizedPercent), defaults), "净值为正但净年化 8.35% 低于 10%");
        Assert.IsFalse(ArbitrageRadarService.MeetsThreshold(FundingSpread("BTC", 3m), veryLowThreshold), "毛收益覆盖不了成本时，阈值再低也不算机会");
    }

    [TestMethod]
    public async Task Scan_RecordsOnlyFundingOpportunitiesThatMeetTheAlertCondition()
    {
        using var harness = new Harness(enabled: true);
        var snapshot = Snapshot([
            FundingSpread("BTC", QualifyingGrossAnnualizedPercent),
            FundingSpread("ETH", BelowThresholdGrossAnnualizedPercent),
            SpotPerpCarry("SOL", QualifyingGrossAnnualizedPercent, new OpportunityLeg("Binance", "SOLUSDT")),
            CexDex("PEPE", dexPrice: 101.5m, poolLiquidityUsd: 20_000_000m)
        ]);
        harness.Scanner.Result = snapshot;

        await harness.ScanAsync();

        var recorded = (await harness.RecordedAsync()).Pending;
        CollectionAssert.AreEquivalent(new[] { "BTC", "SOL" }, recorded.Select(record => record.Symbol).ToArray(), "低于阈值的、CEX-DEX 价差都不记");
        var btc = recorded.Single(record => record.Symbol == "BTC");
        Assert.AreEqual(new OpportunityLeg("Hyperliquid", "BTC"), btc.IncomeLeg);
        Assert.AreEqual(new OpportunityLeg("Binance", "BTCUSDT"), btc.PayLeg);
        Assert.AreEqual(snapshot.UpdatedAt, btc.CreatedAt, "记录时刻取这次扫描完成的时刻");
        var sol = recorded.Single(record => record.Symbol == "SOL");
        Assert.AreEqual(new OpportunityLeg("Binance", "SOLUSDT"), sol.IncomeLeg);
        Assert.IsNull(sol.PayLeg, "期现结构的多头腿是现货，没有支付侧永续腿");
    }

    [TestMethod]
    public async Task Recording_DoesNotDependOnTheAlertSwitch()
    {
        using var harness = new Harness(enabled: true);
        harness.Setting.ArbitrageRadar.AlertsEnabled = false;
        harness.Scanner.Result = OneQualifying;

        await harness.ScanAsync();

        Assert.HasCount(0, harness.Raised);
        Assert.AreEqual(1, (await harness.RecordedAsync()).Summary.Total, "战绩是雷达自己的验证回路，关掉告警不能让它停摆");
    }

    [TestMethod]
    public async Task Recording_AContinuingOpportunityIsRecordedOnceAcrossScans()
    {
        using var harness = new Harness(enabled: true);
        harness.Scanner.Result = OneQualifying;

        await harness.ScanAsync();
        await harness.ScanAsync();

        Assert.AreEqual(1, (await harness.RecordedAsync()).Summary.Total, "每 5 分钟扫一次，持续存在的机会在 7 天窗口内只算一个样本");
    }

    [TestMethod]
    public async Task RecordingFailure_DoesNotBreakTheScanTheAlertsOrTheSnapshot()
    {
        using var harness = new Harness(enabled: true, brokenRecordStore: true);
        harness.Scanner.Result = OneQualifying;
        RadarSnapshot? published = null;
        harness.Service.SnapshotUpdated += value => published = value;

        await harness.ScanAsync();

        Assert.AreSame(OneQualifying, harness.Service.Latest);
        Assert.AreSame(OneQualifying, published);
        Assert.HasCount(1, harness.Raised, "战绩库写不进去只记日志，不能挡住告警与页面");
    }

    [TestMethod]
    public void Dispose_StopsTheBackgroundLoopPromptly()
    {
        var harness = new Harness(enabled: true);
        var started = DateTime.UtcNow;

        harness.Dispose();

        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "取消后循环应立即退出，而不是等启动延迟或扫描间隔");
        Assert.AreEqual(0, harness.Scanner.Calls);
    }
}
