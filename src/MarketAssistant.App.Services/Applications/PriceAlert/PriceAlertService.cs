using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.Logging;
using static MarketAssistant.Infrastructure.Core.CryptoSymbolConverter;

namespace MarketAssistant.Applications.PriceAlert;

/// <summary>
/// 价格预警服务，监听 WebSocket 价格并触发通知。
/// 持久化通过 SQLite（market.db）实现，规则在启动时异步加载到内存。
/// </summary>
public sealed partial class PriceAlertService : SqliteServiceBase, IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan ASharePollingInterval = TimeSpan.FromSeconds(20);

    /// <summary>链上代币无推送：按 DEX 报价轮询。与实时行情服务共用 10 秒报价缓存，30 秒一轮不增加额外请求压力。</summary>
    private static readonly TimeSpan DefaultChainTokenPollingInterval = TimeSpan.FromSeconds(30);

    private readonly BinanceWebSocketService _wsService;
    private readonly IAlertCenterService _alertCenterService;
    private readonly IUserSettingService _userSettingService;
    private readonly ClsQuoteClient _clsClient;
    private readonly ChainTokenMarketService _chainTokenMarketService;
    private readonly TimeSpan _chainTokenPollingInterval;
    private readonly AlertRuleSymbolResolver _symbolResolver;

    private readonly object _syncRoot = new();
    private readonly object _initializationLock = new();
    private Task? _initializationTask;
    private List<PriceAlertRule> _rules = [];
    private readonly CancellationTokenSource _pollingCts = new();
    private readonly SemaphoreSlim _subscriptionLock = new(1, 1);
    private Task? _pollingTask;
    private Task? _chainTokenPollingTask;
    private Task? _subscriptionTask;

    /// <summary>
    /// 自选股批量规则的运行时状态：(规则ID, 符号) → 规则副本。
    /// 持久化规则只是模板；每个符号需要独立的去抖/冷却/触发计数运行态。
    /// </summary>
    private readonly Dictionary<(string RuleId, string Symbol), PriceAlertRule> _scopedRuleStates = [];

    public IReadOnlyList<PriceAlertRule> Rules
    {
        get
        {
            lock (_syncRoot)
            {
                return [.. _rules];
            }
        }
    }
    public event Action? RulesChanged;
    public event Action<PriceAlertRule>? RuleQuoteUpdated;

    public PriceAlertService(
        BinanceWebSocketService wsService,
        IAlertCenterService alertCenterService,
        IUserSettingService userSettingService,
        ClsQuoteClient clsClient,
        ChainTokenMarketService chainTokenMarketService,
        AlertRuleSymbolResolver symbolResolver,
        ILogger<PriceAlertService> logger,
        string? dbPath = null,
        TimeSpan? chainTokenPollingInterval = null)
        : base(logger, dbPath)
    {
        _wsService = wsService;
        _alertCenterService = alertCenterService;
        _userSettingService = userSettingService;
        _clsClient = clsClient;
        _chainTokenMarketService = chainTokenMarketService;
        _chainTokenPollingInterval = chainTokenPollingInterval ?? DefaultChainTokenPollingInterval;
        _symbolResolver = symbolResolver;

        _wsService.PriceUpdated += OnCryptoPriceUpdated;
        WeakReferenceMessenger.Default.Register<AssetFavoritesChanged>(this, OnFavoritesChanged);
        _pollingTask = Task.Run(() => PollASharePricesAsync(_pollingCts.Token));
        _chainTokenPollingTask = Task.Run(() => PollChainTokenPricesAsync(_pollingCts.Token));
    }

    private void OnFavoritesChanged(object recipient, AssetFavoritesChanged message)
    {
        _symbolResolver.InvalidateCache();
        _ = RefreshWatchlistOnFavoritesChangedAsync();
    }

    private async Task RefreshWatchlistOnFavoritesChangedAsync()
    {
        await _symbolResolver.WarmWatchlistCacheAsync(MarketType.Crypto, _pollingCts.Token);
        await _symbolResolver.WarmWatchlistCacheAsync(MarketType.AShare, _pollingCts.Token);
        await RefreshCryptoSubscriptionSafeAsync();
    }

    /// <summary>
    /// 从数据库异步加载规则到内存，并订阅活跃的虚拟币规则。
    /// 应在应用启动时调用。
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_initializationLock)
        {
            // 初始化是共享单飞任务，内部固定用 None：
            // 首个调用者的令牌被固化进任务后，其取消会让后续所有调用方都拿到失败结果
            _initializationTask ??= InitializeCoreAsync(CancellationToken.None);
            return _initializationTask;
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        await LoadRulesAsync(cancellationToken);
        // 预热自选股缓存：首批价格 tick 到达时批量规则即可匹配，不必等冷缓存预热
        await _symbolResolver.WarmWatchlistCacheAsync(MarketType.Crypto, cancellationToken);
        await _symbolResolver.WarmWatchlistCacheAsync(MarketType.AShare, cancellationToken);
        await RefreshCryptoSubscriptionSafeAsync();
    }

    private Task EnsureServiceInitializedAsync(CancellationToken cancellationToken) =>
        InitializeAsync(cancellationToken);

    public async Task AddRuleAsync(PriceAlertRule rule, CancellationToken cancellationToken = default)
    {
        // 链上代币的 K 线来自限速的 GeckoTerminal，撑不住周期性指标评估：创建入口一次性拒绝
        if (rule.IsIndicatorCondition && CryptoAssetRef.IsChainToken(rule.AssetCode))
            throw new FriendlyException("链上代币暂不支持指标类告警（量比、MACD、RSI、KDJ、布林、均线），请改用价格或涨跌幅条件");

        // 轮询取到的报价按规范键索引（EVM 地址小写、链名归一）；规则里存成别的写法（如校验和大小写、eth:）会永远匹配不上而静默不告警，入口一次归一
        if (CryptoAssetRef.IsChainToken(rule.AssetCode))
            rule.AssetCode = CryptoAssetRef.Parse(rule.AssetCode).Key;

        await EnsureServiceInitializedAsync(cancellationToken);
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO price_alert_rules (id, asset_code, asset_name, market_type, condition, target_price, is_one_time, triggered, enabled, created_at, max_trigger_count, confirm_ticks, confirm_seconds, cooldown_minutes, trading_impact, scope, kline_type)
            VALUES (@id, @assetCode, @assetName, @marketType, @condition, @targetPrice, @isOneTime, @triggered, @enabled, @createdAt, @maxTriggerCount, @confirmTicks, @confirmSeconds, @cooldownMinutes, @tradingImpact, @scope, @klineType)
            """;
        cmd.Parameters.AddWithValue("@id", rule.Id);
        cmd.Parameters.AddWithValue("@assetCode", rule.AssetCode);
        cmd.Parameters.AddWithValue("@assetName", rule.AssetName);
        cmd.Parameters.AddWithValue("@marketType", (int)rule.MarketType);
        cmd.Parameters.AddWithValue("@condition", (int)rule.Condition);
        cmd.Parameters.AddWithValue("@targetPrice", (double)rule.TargetPrice);
        cmd.Parameters.AddWithValue("@isOneTime", rule.IsOneTime ? 1 : 0);
        cmd.Parameters.AddWithValue("@triggered", rule.Triggered ? 1 : 0);
        cmd.Parameters.AddWithValue("@enabled", rule.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@createdAt", rule.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@maxTriggerCount", rule.MaxTriggerCount);
        cmd.Parameters.AddWithValue("@confirmTicks", rule.ConfirmTicks);
        cmd.Parameters.AddWithValue("@confirmSeconds", rule.ConfirmSeconds);
        cmd.Parameters.AddWithValue("@cooldownMinutes", rule.CooldownMinutes);
        cmd.Parameters.AddWithValue("@tradingImpact", (int)rule.TradingImpact);
        cmd.Parameters.AddWithValue("@scope", (int)rule.Scope);
        cmd.Parameters.AddWithValue("@klineType", (int)rule.KLineType);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        lock (_syncRoot)
        {
            _rules.Add(rule);
        }

        RulesChanged?.Invoke();
        QueueCryptoSubscriptionRefresh();
    }

    /// <summary>
    /// 原地更新规则配置：保留 Id、CreatedAt 与启停状态，历史告警与规则的关联不因改阈值而断裂。
    /// 条件已变，触发状态复位重新评估；旧配置为确认级时先按旧标题释放联动门，避免门按新标题永远解不开。
    /// </summary>
    public async Task UpdateRuleAsync(PriceAlertRule updated, CancellationToken cancellationToken = default)
    {
        if (updated.IsIndicatorCondition && CryptoAssetRef.IsChainToken(updated.AssetCode))
            throw new FriendlyException("链上代币暂不支持指标类告警（量比、MACD、RSI、KDJ、布林、均线），请改用价格或涨跌幅条件");

        if (CryptoAssetRef.IsChainToken(updated.AssetCode))
            updated.AssetCode = CryptoAssetRef.Parse(updated.AssetCode).Key;

        await EnsureServiceInitializedAsync(cancellationToken);

        PriceAlertRule? existing;
        lock (_syncRoot)
        {
            existing = _rules.FirstOrDefault(r => r.Id == updated.Id);
        }

        if (existing == null)
            return;

        // 旧配置快照：联动门按旧标题登记，释放必须用旧配置拼标题
        var oldSnapshot = new PriceAlertRule
        {
            Id = existing.Id,
            AssetCode = existing.AssetCode,
            AssetName = existing.AssetName,
            MarketType = existing.MarketType,
            Condition = existing.Condition,
            TargetPrice = existing.TargetPrice,
            Scope = existing.Scope,
            KLineType = existing.KLineType,
            TradingImpact = existing.TradingImpact
        };

        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE price_alert_rules
            SET asset_code = @assetCode, asset_name = @assetName, market_type = @marketType,
                condition = @condition, target_price = @targetPrice, is_one_time = @isOneTime,
                triggered = 0, max_trigger_count = @maxTriggerCount, confirm_ticks = @confirmTicks,
                confirm_seconds = @confirmSeconds, cooldown_minutes = @cooldownMinutes,
                trading_impact = @tradingImpact, scope = @scope, kline_type = @klineType
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", updated.Id);
        cmd.Parameters.AddWithValue("@assetCode", updated.AssetCode);
        cmd.Parameters.AddWithValue("@assetName", updated.AssetName);
        cmd.Parameters.AddWithValue("@marketType", (int)updated.MarketType);
        cmd.Parameters.AddWithValue("@condition", (int)updated.Condition);
        cmd.Parameters.AddWithValue("@targetPrice", (double)updated.TargetPrice);
        cmd.Parameters.AddWithValue("@isOneTime", updated.IsOneTime ? 1 : 0);
        cmd.Parameters.AddWithValue("@maxTriggerCount", updated.MaxTriggerCount);
        cmd.Parameters.AddWithValue("@confirmTicks", updated.ConfirmTicks);
        cmd.Parameters.AddWithValue("@confirmSeconds", updated.ConfirmSeconds);
        cmd.Parameters.AddWithValue("@cooldownMinutes", updated.CooldownMinutes);
        cmd.Parameters.AddWithValue("@tradingImpact", (int)updated.TradingImpact);
        cmd.Parameters.AddWithValue("@scope", (int)updated.Scope);
        cmd.Parameters.AddWithValue("@klineType", (int)updated.KLineType);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        lock (_syncRoot)
        {
            existing.AssetCode = updated.AssetCode;
            existing.AssetName = updated.AssetName;
            existing.MarketType = updated.MarketType;
            existing.Condition = updated.Condition;
            existing.TargetPrice = updated.TargetPrice;
            existing.IsOneTime = updated.IsOneTime;
            existing.MaxTriggerCount = updated.MaxTriggerCount;
            existing.ConfirmTicks = updated.ConfirmTicks;
            existing.ConfirmSeconds = updated.ConfirmSeconds;
            existing.CooldownMinutes = updated.CooldownMinutes;
            existing.TradingImpact = updated.TradingImpact;
            existing.Scope = updated.Scope;
            existing.KLineType = updated.KLineType;
            existing.Triggered = false;
        }

        // 配置已变：批量规则的符号运行时副本按旧配置生成，全部作废重建
        var removedScoped = RemoveScopedRuleStates(updated.Id);

        if (oldSnapshot.TradingImpact == AlertTradingImpact.RequireConfirmation)
            await ClearRuleTradingGatesAsync(oldSnapshot, removedScoped);

        RulesChanged?.Invoke();
        QueueCryptoSubscriptionRefresh();
    }

    public async Task RemoveRuleAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await EnsureServiceInitializedAsync(cancellationToken);

        PriceAlertRule? rule;
        lock (_syncRoot)
        {
            rule = _rules.FirstOrDefault(r => r.Id == ruleId);
        }

        if (rule == null)
            return;

        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM price_alert_rules WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", ruleId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        lock (_syncRoot)
        {
            _rules.RemoveAll(r => r.Id == ruleId);
        }

        var removedScoped = RemoveScopedRuleStates(ruleId);

        // 规则删除后不再跟踪其条件区间，必须释放可能残留的确认级联动门，
        // 否则该标的的 AI 交易信号会被永久强制人工确认（仅重启可解）
        if (rule.TradingImpact == AlertTradingImpact.RequireConfirmation)
            await ClearRuleTradingGatesAsync(rule, removedScoped);

        RulesChanged?.Invoke();
        QueueCryptoSubscriptionRefresh();
    }

    public async Task ToggleRuleAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await EnsureServiceInitializedAsync(cancellationToken);

        PriceAlertRule? rule;
        bool newEnabled;
        lock (_syncRoot)
        {
            rule = _rules.FirstOrDefault(r => r.Id == ruleId);
            if (rule == null) return;

            newEnabled = !rule.Enabled;
        }

        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE price_alert_rules SET enabled = @enabled, triggered = 0 WHERE id = @id";
        cmd.Parameters.AddWithValue("@enabled", newEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", ruleId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        lock (_syncRoot)
        {
            rule = _rules.FirstOrDefault(r => r.Id == ruleId);
            if (rule == null) return;

            rule.Enabled = newEnabled;
            rule.Triggered = false;
        }

        // 停用时清理批量规则的符号运行时状态，避免自选股集合外的状态残留
        var removedScoped = !newEnabled ? RemoveScopedRuleStates(ruleId) : [];

        // 禁用确认级规则时释放交易联动门：规则已不再跟踪条件区间，
        // 否则该标的 AI 交易信号会被永久强制人工确认（仅重启可解）
        if (!newEnabled && rule.TradingImpact == AlertTradingImpact.RequireConfirmation)
            await ClearRuleTradingGatesAsync(rule, removedScoped);

        RulesChanged?.Invoke();
        QueueCryptoSubscriptionRefresh();
    }

    private void OnCryptoPriceUpdated(string symbol, decimal lastPrice, decimal changePercent)
    {
        List<PriceAlertRule> priceRules;
        lock (_syncRoot)
        {
            // 指标类规则由 IndicatorAlertEvaluator 周期评估，不走价格 tick 路径；链上代币由 DEX 轮询评估，不是币安交易对
            priceRules = [.. _rules.Where(r =>
                r.MarketType == MarketType.Crypto && r.Enabled && !r.IsIndicatorCondition
                && !CryptoAssetRef.IsChainToken(r.AssetCode))];
        }

        foreach (var rule in priceRules)
        {
            if (rule.Scope == AlertScope.Watchlist)
            {
                // 批量规则按缓存的自选股集合匹配；冷缓存时预热并跳过本次 tick
                var watchlist = _symbolResolver.GetCachedWatchlistSymbols(MarketType.Crypto);
                if (watchlist == null)
                {
                    _ = _symbolResolver.WarmWatchlistCacheAsync(MarketType.Crypto);
                    continue;
                }

                if (!watchlist.Any(code => ToBinanceFormat(code).Equals(symbol, StringComparison.OrdinalIgnoreCase)))
                    continue;

                EvaluateScopedPriceRule(rule, symbol, lastPrice, changePercent);
                continue;
            }

            if (!ToBinanceFormat(rule.AssetCode).Equals(symbol, StringComparison.OrdinalIgnoreCase))
                continue;

            UpdateRuleQuoteAndEvaluate(rule.Id, lastPrice, changePercent);
        }
    }

    /// <summary>
    /// 评估自选股批量规则的单个符号：取（或新建）该符号的运行时副本后按既有状态机评估，
    /// 每个符号的去抖/冷却/触发计数互相独立。
    /// </summary>
    private void EvaluateScopedPriceRule(PriceAlertRule template, string symbol, decimal lastPrice, decimal? changePercent)
    {
        var scoped = ResolveScopedRule(template, symbol);
        if (scoped == null)
            return;

        EvaluateRule(scoped, lastPrice, changePercent, metric: null);
    }

    /// <summary>取（或新建）批量规则在某符号下的运行时副本；规则已停用返回 null。</summary>
    private PriceAlertRule? ResolveScopedRule(PriceAlertRule template, string symbol)
    {
        if (template.Scope != AlertScope.Watchlist)
            return template.Enabled ? template : null;

        var normalized = AlertEvent.NormalizeSymbol(symbol);
        lock (_syncRoot)
        {
            var key = (template.Id, normalized);
            if (!_scopedRuleStates.TryGetValue(key, out var scoped))
            {
                scoped = template.CloneForSymbol(symbol);
                _scopedRuleStates[key] = scoped;
            }

            scoped.Enabled = template.Enabled;
            return scoped.Enabled ? scoped : null;
        }
    }

    /// <summary>清理某条批量规则的全部符号运行时状态（规则删除/停用时调用，避免字典无限增长）。</summary>
    private List<PriceAlertRule> RemoveScopedRuleStates(string ruleId)
    {
        var removed = new List<PriceAlertRule>();
        lock (_syncRoot)
        {
            var keys = _scopedRuleStates.Keys.Where(key => key.RuleId == ruleId).ToList();
            foreach (var key in keys)
            {
                if (_scopedRuleStates.Remove(key, out var scoped))
                    removed.Add(scoped);
            }
        }
        return removed;
    }

    /// <summary>
    /// 删除或停用确认级规则时释放联动门：自选股批量规则按实际登记的每个符号副本逐一释放，
    /// 单标的规则直接按规则本体释放。
    /// </summary>
    private async Task ClearRuleTradingGatesAsync(PriceAlertRule rule, List<PriceAlertRule> removedScoped)
    {
        if (rule.Scope == AlertScope.Watchlist)
        {
            foreach (var scoped in removedScoped)
                await RaiseAlertClearedSafeAsync(scoped);
            return;
        }

        await RaiseAlertClearedSafeAsync(rule);
    }

    private void UpdateRuleQuoteAndEvaluate(string ruleId, decimal lastPrice, decimal? changePercent = null)
    {
        PriceAlertRule? rule;
        lock (_syncRoot)
        {
            rule = _rules.FirstOrDefault(r => r.Id == ruleId && r.Enabled);
        }

        if (rule == null)
            return;

        EvaluateRule(rule, lastPrice, changePercent, metric: null);
    }

    /// <summary>
    /// 指标规则单符号评估（由 <see cref="IndicatorAlertEvaluator"/> 周期调用）：
    /// 对指定符号用度量快照更新该规则的触发状态并上报告警。
    /// </summary>
    public Task EvaluateIndicatorRuleAsync(
        PriceAlertRule rule, string symbol, AlertRuleMetric metric, CancellationToken cancellationToken = default)
    {
        var scoped = ResolveScopedRule(rule, symbol);
        if (scoped == null)
            return Task.CompletedTask;

        EvaluateRule(scoped, metric.ClosePrice ?? 0m, changePercent: null, metric);
        return Task.CompletedTask;
    }

    /// <summary>指标规则本轮评估结束：清理已不属于自选股集合的运行时状态。</summary>
    public void CompleteIndicatorRuleEvaluation(PriceAlertRule rule, IReadOnlyList<string> symbols)
        => PruneScopedRuleStates(rule, symbols);

    /// <summary>清理批量规则中已不属于当前符号集合的运行时状态（自选股移除后防止字典无限增长）。</summary>
    private void PruneScopedRuleStates(PriceAlertRule template, IReadOnlyList<string> symbols)
    {
        if (template.Scope != AlertScope.Watchlist)
            return;

        var active = symbols.Select(AlertEvent.NormalizeSymbol).ToHashSet(StringComparer.Ordinal);
        var pruned = new List<PriceAlertRule>();
        lock (_syncRoot)
        {
            var stale = _scopedRuleStates.Keys
                .Where(key => key.RuleId == template.Id && !active.Contains(key.Symbol))
                .ToList();
            foreach (var key in stale)
            {
                if (_scopedRuleStates.Remove(key, out var scoped))
                    pruned.Add(scoped);
            }
        }

        if (template.TradingImpact == AlertTradingImpact.RequireConfirmation)
        {
            foreach (var scoped in pruned)
                _ = RaiseAlertClearedSafeAsync(scoped);
        }
    }

    /// <summary>
    /// 规则评估核心：更新行情与触发状态，按需上报告警、解除交易联动门、停用一次性规则。
    /// 价格与指标两类条件共用同一状态机（去抖 / 冷却 / 限次 / 联动门）。
    /// </summary>
    private void EvaluateRule(PriceAlertRule rule, decimal price, decimal? changePercent, AlertRuleMetric? metric)
    {
        bool shouldNotify;
        bool shouldClearGate;
        bool autoDisabled;
        lock (_syncRoot)
        {
            rule.UpdateQuote(price, changePercent, DateTime.UtcNow);
            shouldNotify = rule.UpdateTriggerState(price, changePercent, metric);
            if (shouldNotify)
                rule.NotifyTriggered();

            // 条件离开区间：确认级告警释放交易联动门（AI 信号恢复正常决策路径）
            shouldClearGate = rule.ShouldClearTradingGate;
            if (shouldClearGate)
                rule.ResetTradingGate();

            // 一次性告警首次触发后自动停用；重新启用需用户手动操作开关
            autoDisabled = shouldNotify && rule.IsOneTime;
            if (autoDisabled)
                rule.Enabled = false;
        }

        // 批量规则的符号副本不向 UI 回写单一符号的行情（一行代表多个符号）
        if (!rule.IsScopedClone)
            RuleQuoteUpdated?.Invoke(rule);

        if (shouldClearGate)
            _ = RaiseAlertClearedSafeAsync(rule);

        if (autoDisabled)
        {
            // 一次性规则触发后即停用，不再跟踪条件区间。其确认级告警在上报时已按 IsOneTime
            // 降为 None、未登记联动门，无需在此释放；仅持久化停用状态并刷新订阅
            _ = PersistRuleDisabledAsync(rule.Id);
            QueueCryptoSubscriptionRefresh();
        }

        if (!shouldNotify)
            return;

        _ = RaiseAlertSafeAsync(rule, price, changePercent, metric);

        RulesChanged?.Invoke();
    }

}
