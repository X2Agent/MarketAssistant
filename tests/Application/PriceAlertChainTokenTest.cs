using System.Collections.Concurrent;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Charts;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Applications.Technical;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Infrastructure;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 链上代币价格告警：不进币安订阅与 tick 路径，由 DEX 轮询评估；指标类条件在创建入口被拒，
/// 封禁前落库的存量指标规则在评估阶段被跳过；规则键（Solana 区分大小写）与告警标的经持久化后保持原样。
/// DexScreener 用 HTTP 桩，数据库用临时文件。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PriceAlertChainTokenTest
{
    private const string SolanaKey = $"solana:{BonkMint}";

    private sealed class Harness : IAsyncDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly TaskCompletionSource<AlertEvent> _firstAlert = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstQuote = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Harness(string priceUsd = "0.000005000")
        {
            Handler = new StubHttpHandler(_ => StubHttpHandler.Json(
                $"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", priceUsd, 5_000_000m)}]"));
            Factory = Handler.CreateFactory(name => name == "GeckoTerminal"
                ? new Uri("https://api.geckoterminal.com/api/v2/")
                : new Uri("https://api.dexscreener.com/"));
            DbPath = Path.Combine(_directory.Path, "market.db");

            AlertCenter.Setup(center => center.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
                .Callback<AlertEvent, CancellationToken>((alert, _) =>
                {
                    Raised.Enqueue(alert);
                    _firstAlert.TrySetResult(alert);
                })
                .Returns(Task.CompletedTask);

            Service = CreateService();
            Service.RuleQuoteUpdated += _ => _firstQuote.TrySetResult();
        }

        public StubHttpHandler Handler { get; }

        public IHttpClientFactory Factory { get; }

        public string DbPath { get; }

        public Mock<IAlertCenterService> AlertCenter { get; } = new();

        public ConcurrentQueue<AlertEvent> Raised { get; } = new();

        public CapturingLogger<PriceAlertService> Logs { get; } = new();

        public PriceAlertService Service { get; }

        public Task<AlertEvent> FirstAlert => _firstAlert.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task FirstQuote => _firstQuote.Task.WaitAsync(TimeSpan.FromSeconds(5));

        /// <summary>同一数据库上的一个全新服务实例，相当于应用重启。</summary>
        public PriceAlertService CreateService()
        {
            var favorites = new Mock<IFavoriteService>();
            favorites.Setup(service => service.GetFavoritesCodesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<FavoriteAsset>());
            var services = new ServiceCollection();
            services.AddKeyedSingleton(MarketType.Crypto, favorites.Object);
            services.AddKeyedSingleton(MarketType.AShare, favorites.Object);

            var chainTokens = new ChainTokenMarketService(
                new DexScreenerClient(Factory, NullLogger<DexScreenerClient>.Instance),
                new GeckoTerminalClient(Factory, NullLogger<GeckoTerminalClient>.Instance),
                new MemoryCache(new MemoryCacheOptions()));

            return new PriceAlertService(
                new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance),
                AlertCenter.Object,
                Mock.Of<IUserSettingService>(),
                new ClsQuoteClient(Factory),
                chainTokens,
                new AlertRuleSymbolResolver(services.BuildServiceProvider(), NullLogger<AlertRuleSymbolResolver>.Instance),
                Logs,
                DbPath,
                chainTokenPollingInterval: TimeSpan.FromMilliseconds(50));
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            _directory.Dispose();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private static PriceAlertRule ChainRule(AlertCondition condition, decimal target, string key = PepeKey) => new()
    {
        AssetCode = key,
        AssetName = "PEPE · Ethereum",
        MarketType = MarketType.Crypto,
        Condition = condition,
        TargetPrice = target,
        Enabled = true
    };

    /// <summary>把一条链上代币指标规则直接写进持久层，模拟创建封禁上线前留下的存量规则。</summary>
    private static async Task InsertLegacyChainIndicatorRuleAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO price_alert_rules
                (id, asset_code, asset_name, market_type, condition, target_price, is_one_time,
                 triggered, enabled, created_at, max_trigger_count, confirm_ticks, confirm_seconds,
                 cooldown_minutes, trading_impact, scope, kline_type)
            VALUES
                (@id, @code, @name, @market, @condition, @target, 0, 0, 1, @createdAt, 0, 0, 0, 0, 0, @scope, @kline)
            """;
        cmd.Parameters.AddWithValue("@id", "legacy-chain-indicator");
        cmd.Parameters.AddWithValue("@code", PepeKey);
        cmd.Parameters.AddWithValue("@name", "PEPE · Ethereum");
        cmd.Parameters.AddWithValue("@market", (int)MarketType.Crypto);
        cmd.Parameters.AddWithValue("@condition", (int)AlertCondition.RsiAbove);
        cmd.Parameters.AddWithValue("@target", 70.0);
        cmd.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@scope", (int)AlertScope.Single);
        cmd.Parameters.AddWithValue("@kline", (int)KLineType.Daily);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>只记录调用的 K 线服务替身：指标评估器不该为链上代币规则来取 K 线。</summary>
    private sealed class RecordingKLineService(List<string> requestedSymbols) : IKLineService
    {
        public Task<List<KLineData>> GetKLineDataAsync(string code, KLineType kLineType, int count = 250)
        {
            requestedSymbols.Add(code);
            return Task.FromResult(new List<KLineData>());
        }
    }

    [TestMethod]
    public async Task PriceAboveRule_IsEvaluatedByDexPolling_AndRaisesOneAlertWithDisplayTitle()
    {
        await using var harness = new Harness();

        await harness.Service.AddRuleAsync(ChainRule(AlertCondition.PriceAbove, 0.000004m));

        var alert = await harness.FirstAlert;
        Assert.AreEqual(AlertSource.PriceAlert, alert.Source);
        Assert.AreEqual(MarketType.Crypto, alert.MarketType);
        Assert.AreEqual(PepeKey, alert.Symbol, "告警标的保留规范键，回跳与去重不依赖展示文本");
        Assert.AreEqual("PEPE · Ethereum(0x6982…1933) 涨破 0.000004000", alert.Title);
        Assert.AreEqual("当前 0.000005000，已进入告警区间", alert.Content);

        // 价格持续在区间内，后续轮询不应重复触发
        await Task.Delay(300);
        Assert.AreEqual(1, harness.Raised.Count);
    }

    [TestMethod]
    public async Task ChainTokenRule_WithNonCanonicalKey_IsNormalizedAtCreationSoPollingMatchesTheQuote()
    {
        await using var harness = new Harness();

        // 校验和大小写的地址 + 链别名：报价按规范键（小写地址、ethereum）索引，不归一就永远匹配不上、规则静默不告警
        await harness.Service.AddRuleAsync(
            ChainRule(AlertCondition.PriceAbove, 0.000004m, "ETH:0x6982508145454Ce325dDbE47a25d4ec3d2311933"));

        Assert.AreEqual(PepeKey, harness.Service.Rules.Single().AssetCode);
        var alert = await harness.FirstAlert;
        Assert.AreEqual(PepeKey, alert.Symbol);
    }

    [TestMethod]
    public async Task ChainTokenRule_WithInvalidAddress_IsRejectedAtCreation()
    {
        await using var harness = new Harness();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() =>
            harness.Service.AddRuleAsync(ChainRule(AlertCondition.PriceAbove, 0.000004m, "ethereum:0x1234")));

        Assert.IsEmpty(harness.Service.Rules);
    }

    [TestMethod]
    public async Task PriceBelowRule_StaysQuietWhilePriceIsAboveTarget()
    {
        await using var harness = new Harness();

        await harness.Service.AddRuleAsync(ChainRule(AlertCondition.PriceBelow, 0.000004m));
        await harness.FirstQuote;

        Assert.IsEmpty(harness.Raised);
        Assert.AreEqual(0.000005m, harness.Service.Rules.Single().CurrentPrice);
    }

    [TestMethod]
    public async Task IndicatorConditionOnChainToken_IsRejectedAtCreation()
    {
        await using var harness = new Harness();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() =>
            harness.Service.AddRuleAsync(ChainRule(AlertCondition.RsiAbove, 70m)));

        Assert.IsEmpty(harness.Service.Rules);
        Assert.IsEmpty(harness.Handler.RequestUrls);
    }

    [TestMethod]
    public async Task IndicatorEvaluator_SkipsPersistedChainTokenIndicatorRules()
    {
        await using var harness = new Harness();
        // 建表：存量规则直接落库模拟「创建封禁上线前」的数据，绕过 AddRuleAsync 的封禁
        await harness.Service.InitializeAsync();
        await InsertLegacyChainIndicatorRuleAsync(harness.DbPath);

        await using var restarted = harness.CreateService();
        await restarted.InitializeAsync();
        Assert.AreEqual(1, restarted.Rules.Count, "存量规则照常加载，跳过发生在评估阶段");

        var kLineRequests = new List<string>();
        var services = new ServiceCollection()
            .AddKeyedSingleton<IKLineService>(MarketType.Crypto, new RecordingKLineService(kLineRequests))
            .AddKeyedSingleton(MarketType.Crypto, Mock.Of<ITechnicalIndicatorService>())
            .BuildServiceProvider();
        using var evaluator = new IndicatorAlertEvaluator(
            restarted,
            new AlertRuleSymbolResolver(services, NullLogger<AlertRuleSymbolResolver>.Instance),
            services,
            NullLogger<IndicatorAlertEvaluator>.Instance);

        await evaluator.EvaluateAllRulesAsync(CancellationToken.None);

        Assert.IsEmpty(kLineRequests, "封禁前的存量链上指标规则不能每 5 分钟继续打 DEX K 线接口");
        Assert.IsEmpty(harness.Handler.RequestUrls, "评估周期内不该有任何对外请求");
    }

    [TestMethod]
    public async Task ChainTokenRule_DoesNotEnterBinanceSubscription()
    {
        await using var harness = new Harness();

        await harness.Service.AddRuleAsync(ChainRule(AlertCondition.PriceAbove, 0.000004m));
        await harness.FirstQuote;
        // 订阅刷新是排队的后台任务，给它落地的时间再检查有没有因链上键转币安格式而失败
        await Task.Delay(200);

        Assert.IsFalse(
            harness.Logs.Entries.Any(entry => entry.Message.Contains("订阅失败", StringComparison.Ordinal)),
            "链上代币规则不得进入币安订阅：转换会抛错，拖垮同一订阅里所有交易所规则的实时推送");
    }

    [TestMethod]
    public async Task RuleKey_SurvivesRestartWithCaseIntact()
    {
        await using var harness = new Harness();
        await harness.Service.AddRuleAsync(ChainRule(AlertCondition.PriceAbove, 0.00002m, SolanaKey));

        await using var restarted = harness.CreateService();
        await restarted.InitializeAsync();

        Assert.AreEqual(SolanaKey, restarted.Rules.Single().AssetCode);
    }

    [TestMethod]
    public void AlertEvent_NormalizeSymbol_KeepsChainTokenKeyCaseAndUppercasesExchangeCodes()
    {
        Assert.AreEqual("BTCUSDT", AlertEvent.NormalizeSymbol(" btcusdt "));
        Assert.AreEqual(PepeKey, AlertEvent.NormalizeSymbol(PepeKey));
        Assert.AreEqual(SolanaKey, AlertEvent.NormalizeSymbol($" {SolanaKey} "));
    }

    [TestMethod]
    public void AlertEvent_SymbolText_ShowsDisplayCodeForChainTokens()
    {
        Assert.AreEqual("0x6982…1933", new AlertEvent { Symbol = PepeKey }.SymbolText);
        Assert.AreEqual("BTCUSDT", new AlertEvent { Symbol = "BTCUSDT" }.SymbolText);
        Assert.AreEqual("系统", new AlertEvent().SymbolText);
    }
}
