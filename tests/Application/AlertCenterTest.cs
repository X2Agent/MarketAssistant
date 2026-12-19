using System.Globalization;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TestMarketAssistant.Application;

/// <summary>
/// AlertCenterService 集成测试：告警落库、同类合并、未读统计、配额与免打扰抑制、
/// 以及确认级告警的交易联动门（IAlertGate）激活与释放。
/// 使用独立测试标的，用例前后清理 alert_events 中的测试数据。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AlertCenterTest
{
    private const string TestSymbol = "ALERTTEST";
    private const string OkxScope = "crypto-okx-live-futures";
    private const string BinanceScope = "crypto-live-futures";

    private sealed class StubNotificationService : INotificationService
    {
        public List<string> Messages { get; } = [];

        public void ShowSuccess(string message, int durationMs = 3000) => Messages.Add(message);
        public void ShowError(string message, int durationMs = 3000) => Messages.Add(message);
        public void ShowInfo(string message, int durationMs = 3000) => Messages.Add(message);
        public void ShowWarning(string message, int durationMs = 3000) => Messages.Add(message);
    }

    private sealed class StubUserSettingService : IUserSettingService
    {
        public UserSetting CurrentSetting { get; } = new();

        public void LoadSettings() { }
        public void SaveSettings() { }
        public void UpdateSettings(UserSetting setting) { }
        public void UpdateSetting(Action<UserSetting> mutate) => mutate(CurrentSetting);
        public void ResetSettings() { }
    }

    private AlertCenterService _service = null!;
    private StubNotificationService _notification = null!;
    private StubUserSettingService _settings = null!;
    private AlertGate _gate = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _notification = new StubNotificationService();
        _settings = new StubUserSettingService();
        // 用例告警默认属虚拟币市场，当前市场与之保持一致，跨市场抑制由专门用例覆盖
        _settings.CurrentSetting.CurrentMarketType = MarketType.Crypto;
        _gate = new AlertGate();
        _service = new AlertCenterService(
            _notification,
            _settings,
            CreateMarketContext(_settings),
            _gate,
            [],
            LoggerFactory.Create(_ => { }).CreateLogger<AlertCenterService>());

        await _service.InitializeAsync();
        await ExecuteAsync("DELETE FROM alert_events WHERE symbol = @symbol");
    }

    [TestCleanup]
    public async Task Cleanup() => await ExecuteAsync("DELETE FROM alert_events WHERE symbol = @symbol");

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_ShouldPersistAndRaiseAlertRaisedEvent()
    {
        AlertEvent? raised = null;
        _service.AlertRaised += alert => raised = alert;

        await _service.RaiseAlertAsync(CreateAlert("涨破 100"));

        Assert.IsNotNull(raised);
        Assert.AreEqual("涨破 100", raised.Title);

        var stored = await GetTestAlertsAsync();
        Assert.HasCount(1, stored);
        Assert.AreEqual(1, stored[0].OccurrenceCount);
        Assert.IsFalse(stored[0].IsRead);
        // 首条告警弹窗一次；首行是「[级别] 标题」、正文另起一行，长正文被截断时标题仍完整可见
        Assert.HasCount(1, _notification.Messages);
        Assert.AreEqual("[警告] 涨破 100\n测试内容", _notification.Messages[0]);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_SameDedupeKeyWithinMergeWindow_ShouldMergeIntoSingleRecord()
    {
        for (var i = 0; i < 3; i++)
            await _service.RaiseAlertAsync(CreateAlert("重复告警"));

        var stored = await GetTestAlertsAsync();

        Assert.HasCount(1, stored);
        Assert.AreEqual(3, stored[0].OccurrenceCount);
        // 合并触发不重复弹窗
        Assert.HasCount(1, _notification.Messages);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_DuringQuietHours_ShouldSuppressWarningButNotCritical()
    {
        var nowHour = DateTime.Now.Hour;
        _settings.CurrentSetting.AlertQuietHoursEnabled = true;
        _settings.CurrentSetting.AlertQuietStartHour = nowHour;
        _settings.CurrentSetting.AlertQuietEndHour = (nowHour + 1) % 24;

        await _service.RaiseAlertAsync(CreateAlert("静默期警告"));
        await _service.RaiseAlertAsync(CreateAlert("静默期紧急", AlertLevel.Critical));

        var stored = await GetTestAlertsAsync();

        Assert.HasCount(2, stored);
        // 免打扰时段内仅 Critical 触达
        Assert.HasCount(1, _notification.Messages);
        Assert.Contains("静默期紧急", _notification.Messages[0]);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_ConfirmationImpact_ShouldActivateGateUntilCleared()
    {
        var alert = CreateAlert(
            "确认级告警", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation);

        await _service.RaiseAlertAsync(alert);
        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol));

        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "确认级告警");
        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol));
    }

    /// <summary>
    /// 同一标的多条不同条件的确认级规则：门键含标题，各规则独立登记/释放，
    /// 防止后触发覆盖先触发导致门计数无法归零（标的水久门控）。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_MultipleConfirmationRulesSameSymbol_ShouldTrackGatesIndependently()
    {
        var above = CreateAlert("确认级涨破", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation);
        var below = CreateAlert("确认级跌破", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation);

        await _service.RaiseAlertAsync(above);
        await _service.RaiseAlertAsync(below);
        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol));

        // 释放其中一条，另一条仍触发中，门保持生效
        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "确认级涨破");
        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol));

        // 两条全部释放，门应彻底关闭（修复前第二次 Remove 因键被覆盖而失败，门残留）
        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "确认级跌破");
        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol));
    }

    /// <summary>
    /// 同一确认级规则在未解除前重复触发（如合并窗口内多次上报）：
    /// 门计数只应登记一次，单次 RaiseAlertClearedAsync 即可完全释放门控。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_DuplicateConfirmationSameKey_ShouldReleaseGateOnSingleClear()
    {
        for (var i = 0; i < 3; i++)
        {
            await _service.RaiseAlertAsync(CreateAlert(
                "重复确认级告警", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation));
        }

        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol));

        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "重复确认级告警");
        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol),
            "重复触发同一确认级告警后，单次解除应将门计数归零");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_NonConfirmationImpact_ShouldNotTouchGate()
    {
        await _service.RaiseAlertAsync(CreateAlert("普通告警"));

        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol));
    }

    /// <summary>
    /// 两个交易环境各自触发同一条确认级告警（如两个账户的强平预警）：
    /// 联动门按作用域各自登记，解除一个环境不能放开另一个环境，否则那个账户仍在强平边缘却能自动加仓。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_SameAlertInTwoScopes_ShouldTrackGatesIndependently()
    {
        await _service.RaiseAlertAsync(CreateAlert(
            "强平预警", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation, OkxScope));
        await _service.RaiseAlertAsync(CreateAlert(
            "强平预警", AlertLevel.Critical, AlertTradingImpact.RequireConfirmation, BinanceScope));

        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol, OkxScope));
        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol, BinanceScope));

        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "强平预警", OkxScope);

        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol, OkxScope));
        Assert.IsTrue(_gate.IsGated(MarketType.Crypto, TestSymbol, BinanceScope), "另一个环境的门不得被放开");

        await _service.RaiseAlertClearedAsync(
            AlertSource.PriceAlert, MarketType.Crypto, TestSymbol, "强平预警", BinanceScope);
        Assert.IsFalse(_gate.IsGated(MarketType.Crypto, TestSymbol, BinanceScope));
    }

    /// <summary>不同作用域的同标题告警各自合并：一个环境的重复触发不能并进另一个环境的记录。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_RepeatedInTwoScopes_ShouldMergeWithinEachScopeOnly()
    {
        foreach (var scope in new[] { OkxScope, BinanceScope, OkxScope, BinanceScope })
            await _service.RaiseAlertAsync(CreateAlert("强平预警", scope: scope));

        var stored = await GetTestAlertsAsync();

        Assert.HasCount(2, stored);
        Assert.IsTrue(stored.All(alert => alert.OccurrenceCount == 2), "每个作用域各自累计次数");
        CollectionAssert.AreEquivalent(
            new[] { OkxScope, BinanceScope }, stored.Select(alert => alert.Scope).ToArray());
    }

    /// <summary>旧库的 alert_events 没有 scope 列：初始化补列，既有记录读出作用域为空（标的级）。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task Initialize_OnLegacyTableWithoutScopeColumn_ShouldAddColumnAndKeepRows()
    {
        var legacyDbPath = Path.Combine(Path.GetTempPath(), $"alert-legacy-{Guid.NewGuid():N}.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={legacyDbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE alert_events (
                        id TEXT PRIMARY KEY, market_type INTEGER NOT NULL, symbol TEXT NOT NULL DEFAULT '',
                        level INTEGER NOT NULL, source INTEGER NOT NULL, title TEXT NOT NULL,
                        content TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, is_read INTEGER NOT NULL DEFAULT 0,
                        trading_impact INTEGER NOT NULL DEFAULT 0, occurrence_count INTEGER NOT NULL DEFAULT 1);
                    INSERT INTO alert_events (id, market_type, symbol, level, source, title, created_at)
                    VALUES ('legacy-1', 1, 'BTCUSDT', 1, 0, '旧告警', @createdAt);
                    """;
                cmd.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await cmd.ExecuteNonQueryAsync();
            }

            var service = new AlertCenterService(
                _notification, _settings, CreateMarketContext(_settings),
                new AlertGate(), [],
                LoggerFactory.Create(_ => { }).CreateLogger<AlertCenterService>(), legacyDbPath);
            await service.InitializeAsync();
            await service.RaiseAlertAsync(CreateAlert("新告警", scope: OkxScope));

            var alerts = await service.GetRecentAlertsAsync(MarketType.Crypto);
            Assert.AreEqual(string.Empty, alerts.Single(alert => alert.Title == "旧告警").Scope);
            Assert.AreEqual(OkxScope, alerts.Single(alert => alert.Title == "新告警").Scope);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(legacyDbPath);
            File.Delete(legacyDbPath + "-wal");
            File.Delete(legacyDbPath + "-shm");
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MarkAllRead_ShouldClearUnreadCount()
    {
        await _service.RaiseAlertAsync(CreateAlert("未读告警"));
        Assert.AreEqual(1, await CountAsync(
            "SELECT COUNT(*) FROM alert_events WHERE symbol = @symbol AND is_read = 0"));

        await _service.MarkAllReadAsync(MarketType.Crypto);

        Assert.AreEqual(0, await CountAsync(
            "SELECT COUNT(*) FROM alert_events WHERE symbol = @symbol AND is_read = 0"));
        Assert.ContainsSingle(a => a.IsRead, await GetTestAlertsAsync());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task MarketScopedQueries_ShouldOnlyReturnAndMarkThatMarket()
    {
        await _service.RaiseAlertAsync(CreateAlert("虚拟币告警"));
        await _service.RaiseAlertAsync(CreateAlert("A股告警", marketType: MarketType.AShare));

        var cryptoAlerts = await GetTestAlertsAsync(MarketType.Crypto);
        var ashareAlerts = await GetTestAlertsAsync(MarketType.AShare);

        Assert.ContainsSingle(a => a.Title == "虚拟币告警", cryptoAlerts);
        Assert.ContainsSingle(a => a.Title == "A股告警", ashareAlerts);
        Assert.AreEqual(1, await _service.GetUnreadCountAsync(MarketType.Crypto));
        Assert.AreEqual(1, await _service.GetUnreadCountAsync(MarketType.AShare));

        await _service.MarkAllReadAsync(MarketType.Crypto);

        Assert.AreEqual(0, await _service.GetUnreadCountAsync(MarketType.Crypto));
        Assert.AreEqual(1, await _service.GetUnreadCountAsync(MarketType.AShare),
            "标记当前市场已读不得清掉另一市场的未读");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RaiseAlert_OtherMarketAlert_ShouldNotifyOnlyWhenCritical()
    {
        await _service.RaiseAlertAsync(CreateAlert("跨市场警告", marketType: MarketType.AShare));
        Assert.HasCount(1, await GetTestAlertsAsync(MarketType.AShare), "非当前市场告警仍应落库");
        Assert.IsEmpty(_notification.Messages, "非当前市场的非 Critical 告警不应弹窗");

        await _service.RaiseAlertAsync(CreateAlert(
            "跨市场紧急", AlertLevel.Critical, marketType: MarketType.AShare));
        Assert.HasCount(2, await GetTestAlertsAsync(MarketType.AShare));
        Assert.ContainsSingle(message => message.Contains("跨市场紧急"), _notification.Messages);
    }

    /// <summary>
    /// 历史告警保留期裁剪：超过保留期的记录在初始化（应用重启）时被清除，保留期内记录不受影响。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task Initialize_ShouldPruneAlertsBeyondRetentionPeriod()
    {
        await _service.RaiseAlertAsync(CreateAlert("保留期内告警"));
        await InsertRawAlertAsync("超期告警", DateTime.UtcNow.AddDays(-60));
        Assert.HasCount(2, await GetTestAlertsAsync());

        // 新建实例并初始化，模拟应用重启触发裁剪
        var restarted = new AlertCenterService(
            _notification,
            _settings,
            CreateMarketContext(_settings),
            new AlertGate(),
            [],
            LoggerFactory.Create(_ => { }).CreateLogger<AlertCenterService>());
        await restarted.InitializeAsync();

        var stored = await GetTestAlertsAsync();
        Assert.HasCount(1, stored);
        Assert.AreEqual("保留期内告警", stored[0].Title);
    }

    private static MarketContext CreateMarketContext(IUserSettingService settings) =>
        new(settings, new ServiceCollection().BuildServiceProvider());

    private static AlertEvent CreateAlert(
        string title,
        AlertLevel level = AlertLevel.Warning,
        AlertTradingImpact tradingImpact = AlertTradingImpact.None,
        string scope = "",
        MarketType marketType = MarketType.Crypto) => new()
        {
            MarketType = marketType,
            Symbol = TestSymbol,
            Level = level,
            Source = AlertSource.PriceAlert,
            Title = title,
            Content = "测试内容",
            TradingImpact = tradingImpact,
            Scope = scope
        };

    private async Task<List<AlertEvent>> GetTestAlertsAsync(MarketType marketType = MarketType.Crypto)
    {
        var recent = await _service.GetRecentAlertsAsync(marketType, 500);
        return [.. recent.Where(a => a.Symbol == TestSymbol)];
    }

    private static string DbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppInfo.AppName,
        // 与 SqliteServiceBase.UnifiedDbFileName 一致：所有持久化服务共享同一库文件
        "market.db");

    private static async Task ExecuteAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@symbol", TestSymbol);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>直接写入一条指定时间的告警，用于构造超出保留期的历史数据。</summary>
    private static async Task InsertRawAlertAsync(string title, DateTime createdAtUtc)
    {
        await using var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO alert_events (id, market_type, symbol, level, source, title, content, created_at, is_read, trading_impact, occurrence_count)
            VALUES (@id, @marketType, @symbol, @level, @source, @title, @content, @createdAt, 0, 0, 1)
            """;
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@marketType", (int)MarketType.Crypto);
        cmd.Parameters.AddWithValue("@symbol", TestSymbol);
        cmd.Parameters.AddWithValue("@level", (int)AlertLevel.Warning);
        cmd.Parameters.AddWithValue("@source", (int)AlertSource.PriceAlert);
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@content", "测试内容");
        cmd.Parameters.AddWithValue("@createdAt", createdAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@symbol", TestSymbol);
        var result = await cmd.ExecuteScalarAsync();
        return result is long count ? (int)count : 0;
    }
}

