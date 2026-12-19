using System.Collections.Concurrent;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 交易所侧条件单的腿别：同一策略可同时持有止损腿与止盈腿（OCO 语义）。
/// </summary>
public enum ConditionOrderLeg
{
    /// <summary>止损腿（StopMarket / TrailingStopMarket）。</summary>
    Stop,

    /// <summary>止盈腿（TakeProfitMarket）。</summary>
    TakeProfit
}

/// <summary>
/// 交易所侧保护性条件单管理器：为退出型策略维护 reduceOnly 条件单，
/// 使"进程退出或网络中断期间止损失效"的限制不再成立。
///
/// 权威原则：条件单挂出后，平仓由交易所触发（权威），客户端 tick 评估降级为兜底——
/// 对账周期内发现挂单缺失则补挂；策略删除/暂停后挂单残留则撤销孤儿单。
///
/// 双腿（OCO）：策略同时配置止损与止盈时挂两条腿，任一腿成交即撤销另一条腿，
/// 避免"止损成交后止盈单继续挂着变成反向开仓"。
///
/// 对账时机：监控启动、策略集合变化（含编辑后参数漂移撤旧挂新）、每 60 秒周期。
/// 挂单本身无成交，成交后由 OrderStateSyncService 既有对账管线回写持仓与统计，
/// 并经 <see cref="OrderStateSyncService.TradeRecordFilled"/> 事件驱动策略完结。
/// 条件单常驻交易所：监控停止/应用退出不撤单，重启后对账自动接管（这正是兜底价值所在）。
/// </summary>
public sealed partial class ExchangeConditionOrderService
{
    /// <summary>周期对账间隔。覆盖追踪止损激活（峰值首次落库绕过策略变更广播）等旁路状态变化。</summary>
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(60);

    private readonly TradingStrategyService _strategyService;
    private readonly TradeExecutor _tradeExecutor;
    private readonly TradingDataService _dataService;
    private readonly IExchangeClient _exchangeClient;
    private readonly ILogger<ExchangeConditionOrderService> _logger;

    /// <summary>(策略 ID, 腿别) → 在途条件单交易所订单 ID。内存态：重启后由对账重建。</summary>
    private readonly ConcurrentDictionary<(string StrategyId, ConditionOrderLeg Leg), string> _liveOrderIds = new();
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _reconcileCts;
    private Task? _reconcileLoopTask;

    public ExchangeConditionOrderService(
        TradingStrategyService strategyService,
        TradeExecutor tradeExecutor,
        TradingDataService dataService,
        IExchangeClient exchangeClient,
        ILogger<ExchangeConditionOrderService> logger)
    {
        _strategyService = strategyService;
        _tradeExecutor = tradeExecutor;
        _dataService = dataService;
        _exchangeClient = exchangeClient;
        _logger = logger;
    }

    /// <summary>
    /// 判定策略是否应由交易所条件单保护。
    /// 除止损/追踪止损/止盈平仓外，AI 信号策略在首次成交后带有固定护栏价
    /// （StopLossPrice/TakeProfitPrice），同样需要交易所侧保护——否则应用一关，
    /// 护栏就只是本地内存里的两个数字。
    /// </summary>
    public static bool IsProtectiveExitStrategy(TradingStrategy strategy) => strategy.Type switch
    {
        StrategyType.StopLoss => true,
        StrategyType.TrailingStop => true,
        StrategyType.TakeProfit => strategy.Side == OrderSide.Sell,
        StrategyType.AISignal => strategy.ExecutionCount > 0
                                 && (strategy.StopLossPrice > 0 || strategy.TakeProfitPrice > 0)
                                 && (HasCorruptedAiParameters(strategy)
                                     || AISignalParams.TryFromJson(strategy.CustomParams, out var parameters)
                                        && parameters is { ShadowMode: false }),
        _ => false
    };

    /// <summary>策略需要维护的条件单腿别集合；AI 参数损坏时返回空集合，只保留既有订单、不补挂新腿。</summary>
    public static IReadOnlyList<ConditionOrderLeg> ResolveLegs(TradingStrategy strategy)
    {
        var legs = new List<ConditionOrderLeg>();
        switch (strategy.Type)
        {
            case StrategyType.StopLoss:
            case StrategyType.TrailingStop:
                legs.Add(ConditionOrderLeg.Stop);
                break;
            case StrategyType.TakeProfit:
                if (strategy.Side == OrderSide.Sell)
                    legs.Add(ConditionOrderLeg.TakeProfit);
                break;
            case StrategyType.AISignal:
                if (HasCorruptedAiParameters(strategy)
                    || AISignalParams.TryFromJson(strategy.CustomParams, out var parameters) is false
                    || parameters is not { ShadowMode: false })
                {
                    break;
                }

                if (strategy.ExecutionCount > 0 && strategy.StopLossPrice > 0)
                    legs.Add(ConditionOrderLeg.Stop);
                if (strategy.ExecutionCount > 0 && strategy.TakeProfitPrice > 0)
                    legs.Add(ConditionOrderLeg.TakeProfit);
                break;
        }

        return legs;
    }

    /// <summary>AI 参数是否为损坏 JSON。损坏策略参数未知，必须保留既有交易所保护单并停止补挂。</summary>
    private static bool HasCorruptedAiParameters(TradingStrategy strategy) =>
        strategy.Type == StrategyType.AISignal
        && !AISignalParams.TryFromJson(strategy.CustomParams, out _);

    /// <summary>
    /// 条件单参数指纹（类型|腿别|方向|数量|触发价|回调基点）：策略编辑或 AI 护栏更新后与在途挂单比对，
    /// 不一致则撤旧挂新。AI 信号策略按腿取 StopLossPrice / TakeProfitPrice。
    /// </summary>
    internal static string BuildFingerprint(TradingStrategy strategy, ConditionOrderLeg leg, decimal? quantity = null)
    {
        var triggerPrice = strategy.Type == StrategyType.AISignal
            ? (leg == ConditionOrderLeg.Stop ? strategy.StopLossPrice : strategy.TakeProfitPrice) ?? 0m
            : strategy.TriggerPrice;
        var trailingDelta = strategy.Type == StrategyType.TrailingStop && leg == ConditionOrderLeg.Stop
            ? TradeExecutor.ResolveTrailingDeltaBasisPoints(strategy).ToString()
            : string.Empty;
        return FormattableString.Invariant($"{strategy.Type}|{leg}|{strategy.Side}|{quantity ?? strategy.Quantity:G29}|{triggerPrice:G29}|{trailingDelta}");
    }

    /// <summary>判断策略已持久化的指纹串（支持双腿以 ';' 分隔）是否包含指定腿的期望指纹。</summary>
    internal static bool HasMatchingFingerprint(string? storedFingerprint, string expectedLegFingerprint)
    {
        if (string.IsNullOrEmpty(storedFingerprint))
            return false;

        foreach (var segment in storedFingerprint.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(segment, expectedLegFingerprint, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>更新指定腿的指纹片段（保留其余腿的指纹），单腿策略直接返回该腿指纹。</summary>
    internal static string MergeLegFingerprint(
        string? storedFingerprint, ConditionOrderLeg leg, string expectedLegFingerprint)
    {
        if (string.IsNullOrEmpty(storedFingerprint))
            return expectedLegFingerprint;

        var legToken = $"|{leg}|";
        var segments = storedFingerprint
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !segment.Contains(legToken, StringComparison.Ordinal))
            .ToList();
        segments.Add(expectedLegFingerprint);
        return string.Join(';', segments);
    }

    /// <summary>
    /// 指定策略当前是否有在途交易所条件单（客户端触发执行据此跳过，防止双触发）。
    /// 任一腿在途即视为受保护。
    /// </summary>
    public bool HasLiveOrder(string strategyId)
    {
        foreach (var key in _liveOrderIds.Keys)
        {
            if (key.StrategyId.Equals(strategyId, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>策略完结/对账撤销后清理该策略全部在途映射。</summary>
    public void ClearLiveOrder(string strategyId)
    {
        foreach (var key in _liveOrderIds.Keys.ToList())
        {
            if (key.StrategyId.Equals(strategyId, StringComparison.OrdinalIgnoreCase))
                _liveOrderIds.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 启动周期对账循环并执行首次对账（幂等）。由 MarketMonitor 启动时调用。
    /// </summary>
    public async Task StartAsync()
    {
        lock (_lifecycleLock)
        {
            if (_reconcileLoopTask != null)
                return;

            var cts = new CancellationTokenSource();
            _reconcileCts = cts;
            _reconcileLoopTask = Task.Run(() => ReconcileLoopAsync(cts.Token));
        }

        await ReconcileSafeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 停止周期对账循环。不撤销交易所挂单：条件单常驻交易所，监控停止期间保护依然有效，
    /// 重启后对账自动接管。
    /// </summary>
    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _reconcileCts?.Cancel();
            _reconcileCts = null;
            _reconcileLoopTask = null;
        }
    }

    /// <summary>触发一次对账（吞异常记日志，供事件回调 fire-and-forget 调用）。</summary>
    public async Task ReconcileSafeAsync()
    {
        try
        {
            await ReconcileAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "交易所条件单对账失败，将在下个周期重试");
        }
    }

    /// <summary>
    /// 对账：撤销孤儿单、补挂缺失单、参数漂移撤旧挂新。
    /// 通过 _reconcileGate 串行化，避免策略变更风暴下并发对账重复挂单。
    /// </summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        if (!await _reconcileGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        try
        {
            await ReconcileCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    private async Task ReconcileCoreAsync(CancellationToken ct)
    {
        var exchangeClient = _exchangeClient;

        // 合约与现货都走交易所侧保护：合约用 STOP_MARKET / TAKE_PROFIT_MARKET（reduceOnly 双腿），
        // 现货用 STOP_LOSS / TAKE_PROFIT（触发即市价），AI 策略双腿打包为 OCO。
        // 早期实现直接在现货返回、清空映射，导致现货持仓在应用关闭期间完全没有交易所侧保护。
        var activeStrategies = await _strategyService
            .GetStrategiesByStatusAsync(StrategyStatus.Active, ct).ConfigureAwait(false);

        // AI 策略的护栏腿只在确有该策略自己的持仓时才挂：持仓消失后（退出成交、手动平仓、
        // 挂单未成交的"幻影护栏"）不再补挂——现货补挂会生成无持仓保护的裸卖单，
        // 应用关闭期间腿成交后剩下的兄弟腿也会在下个周期作为孤儿被撤销。
        var protectiveStrategies = new List<TradingStrategy>();
        var ownPositionByStrategy = new Dictionary<string, (decimal Remaining, bool IsLong)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var strategy in activeStrategies.Where(IsProtectiveExitStrategy))
        {
            if (strategy.Type != StrategyType.AISignal)
            {
                protectiveStrategies.Add(strategy);
                continue;
            }

            if (HasCorruptedAiParameters(strategy))
            {
                // 参数未知时不做持仓门控：无论本地账本是否可见，都不能把既有交易所保护单当孤儿撤掉。
                // ResolveLegs 对损坏参数返回空集合，本轮也不会补挂新腿。
                protectiveStrategies.Add(strategy);
                _logger.LogWarning(
                    "AI 策略参数损坏，保留既有条件单且本轮不补挂: {StrategyId} {Symbol}",
                    strategy.Id, strategy.Symbol);
                continue;
            }

            var own = await GetOwnOpenPositionAsync(strategy, ct).ConfigureAwait(false);
            if (own.Remaining <= 0)
                continue;

            protectiveStrategies.Add(strategy);
            ownPositionByStrategy[strategy.Id] = own;
        }

        var protectiveIds = protectiveStrategies
            .Select(s => s.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var openOrders = await exchangeClient.GetOpenOrdersAsync(null, ct).ConfigureAwait(false);
        var managedOrders = openOrders
            .Where(o => o.ClientOrderId.StartsWith(
                TradeExecutor.ConditionOrderClientOrderIdPrefix, StringComparison.Ordinal))
            .ToList();

        // 1. 撤销孤儿单：挂单仍在交易所，但对应策略已非活跃保护策略（删除/暂停/完结/编辑后类型不再匹配）
        foreach (var order in managedOrders)
        {
            var (strategyId, _) = ParseClientOrderId(order.ClientOrderId, protectiveIds);
            if (strategyId == null || protectiveIds.Contains(strategyId))
                continue;

            try
            {
                await exchangeClient.CancelOrderAsync(order.Symbol, order.OrderId, ct).ConfigureAwait(false);
                ClearLiveOrder(strategyId);
                _logger.LogInformation(
                    "已撤销孤儿条件单: {Symbol} {OrderId} (策略 {StrategyId})",
                    order.Symbol, order.OrderId, strategyId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "撤销孤儿条件单失败，下个对账周期重试: {OrderId}", order.OrderId);
            }
        }

        // 2. 补挂缺失单 / 参数漂移撤旧挂新（按腿逐个处理）
        foreach (var strategy in protectiveStrategies)
        {
            ct.ThrowIfCancellationRequested();
            var legs = ResolveLegs(strategy);

            // AI 策略的腿方向必须与实际持仓一致：AI 决策驱动开仓方向后，strategy.Side
            // 不再代表持仓方向（合约可反向开空），规格推导用的 Side 要按账本方向临时校正，
            // 否则空仓的护栏腿会以卖出方向挂出、被交易所持续拒单
            if (strategy.Type == StrategyType.AISignal
                && ownPositionByStrategy.TryGetValue(strategy.Id, out var own))
            {
                var originalSide = strategy.Side;
                try
                {
                    strategy.Side = own.IsLong ? OrderSide.Buy : OrderSide.Sell;
                    await PlaceProtectiveLegsAsync(exchangeClient, strategy, own.Remaining, legs, managedOrders, ct)
                        .ConfigureAwait(false);
                }
                finally
                {
                    strategy.Side = originalSide;
                }
                continue;
            }

            await PlaceProtectiveLegsAsync(exchangeClient, strategy, null, legs, managedOrders, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 按腿挂保护单：现货 AI 双腿打包为一个 OCO（现货挂单锁定基础资产，两张独立全量卖单
    /// 的第二张必然因余额被锁定而拒单）；其余场景逐腿挂单。
    /// </summary>
    private async Task PlaceProtectiveLegsAsync(
        IExchangeClient exchangeClient,
        TradingStrategy strategy,
        decimal? quantityOverride,
        IReadOnlyList<ConditionOrderLeg> legs,
        List<ExchangeOrderResult> managedOrders,
        CancellationToken ct)
    {
        // AI 策略挂单数量按实际持仓余量封顶：护栏数量可能与持仓漂移
        // （部分成交未同步、加仓只记增量），超量卖出在现货会卖出用户其他来源的资产
        if (!exchangeClient.IsFutures && strategy.Type == StrategyType.AISignal && legs.Count == 2)
        {
            await EnsureSpotOcoAsync(exchangeClient, strategy, quantityOverride!.Value, managedOrders, ct).ConfigureAwait(false);
            return;
        }

        foreach (var leg in legs)
        {
            await EnsureConditionOrderAsync(exchangeClient, strategy, leg, quantityOverride, managedOrders, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 解析条件单 clientOrderId 为 (策略 ID, 腿别)；无法识别返回 (null, Stop)。
    /// </summary>
    /// <param name="clientOrderId">交易所回显的客户订单 ID。</param>
    /// <param name="knownStrategyIds">
    /// 用于把**短标识**映射回真实策略 ID 的候选集合（见 <see cref="TradeExecutor.ShortStrategyToken"/>）。
    /// 短哈希不可逆，所以必须正向计算候选策略的短标识来比对；
    /// 不传时只能解析完整 ID（旧格式），短 ID 会返回 null。
    /// </param>
    internal static (string? StrategyId, ConditionOrderLeg Leg) ParseClientOrderId(
        string clientOrderId, IEnumerable<string>? knownStrategyIds = null)
    {
        if (string.IsNullOrEmpty(clientOrderId)
            || !clientOrderId.StartsWith(TradeExecutor.ConditionOrderClientOrderIdPrefix, StringComparison.Ordinal))
        {
            return (null, ConditionOrderLeg.Stop);
        }

        var payload = clientOrderId[TradeExecutor.ConditionOrderClientOrderIdPrefix.Length..];
        if (payload.Length < 2)
            return (null, ConditionOrderLeg.Stop);

        var leg = payload[^1] switch
        {
            'S' => ConditionOrderLeg.Stop,
            'T' => ConditionOrderLeg.TakeProfit,
            _ => (ConditionOrderLeg?)null
        };
        if (leg is null)
            return (null, ConditionOrderLeg.Stop);

        var token = payload[..^1];

        // 孤儿单清理的关键语义：token **解析不出来**时必须返回原值而不是 null，
        // 否则"策略已删除"的单会被当成"非本应用的单"而漏撤，保护性挂单会留在交易所。
        // 因此这里始终返回 token，由调用方用 protectiveIds 判断它是否仍是活跃策略；
        // 短标识只在能正向匹配到候选策略时替换成真实 ID。
        if (knownStrategyIds is not null)
        {
            foreach (var strategyId in knownStrategyIds)
            {
                if (string.Equals(TradeExecutor.ShortStrategyToken(strategyId), token, StringComparison.OrdinalIgnoreCase))
                    return (strategyId, leg.Value);
            }
        }

        return (token, leg.Value);
    }

    private async Task EnsureConditionOrderAsync(
        IExchangeClient exchangeClient,
        TradingStrategy strategy,
        ConditionOrderLeg leg,
        decimal? quantityOverride,
        List<ExchangeOrderResult> managedOrders,
        CancellationToken ct)
    {
        // 按场所的 ID 长度上限生成：OKX 的 clOrdId 上限 32，超限时自动改用短标识（绝不截断）
        var clientOrderId = TradeExecutor.BuildConditionOrderClientOrderId(
            strategy.Id, leg, exchangeClient.ClientOrderIdMaxLength);

        // 能力闸门的第二道（第一道在 StrategyConfigViewModel 的创建 / 启动处）：场所不支持追踪止损时，
        // 绝不能"看起来挂上了"——OKX 的 move_stop 与币安的 TRAILING_STOP_MARKET 语义不同。
        if (strategy.Type == StrategyType.TrailingStop && !exchangeClient.SupportsTrailingStop)
        {
            _liveOrderIds.TryRemove((strategy.Id, leg), out _);
            _logger.LogWarning(
                "{Exchange} 不支持追踪止损条件单，策略 {StrategyId} 改由客户端评估保护",
                exchangeClient.ExchangeName, strategy.Id);
            return;
        }
        var existing = managedOrders.FirstOrDefault(o =>
            string.Equals(o.ClientOrderId, clientOrderId, StringComparison.Ordinal));
        var expectedFingerprint = BuildFingerprint(strategy, leg, quantityOverride);
        var legKey = (strategy.Id, leg);

        if (existing != null)
        {
            _liveOrderIds[legKey] = existing.OrderId;
            if (HasMatchingFingerprint(strategy.ConditionOrderFingerprint, expectedFingerprint))
                return;

            // 参数漂移（用户编辑策略或 AI 护栏更新）：撤旧挂新；撤单失败则留待下个周期，避免出现双单
            try
            {
                await exchangeClient.CancelOrderAsync(existing.Symbol, existing.OrderId, ct).ConfigureAwait(false);
                _logger.LogInformation(
                    "策略参数已变化，撤销旧条件单待重挂: {StrategyId} {Leg} {OrderId}",
                    strategy.Id, leg, existing.OrderId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "参数漂移撤单失败，下个对账周期重试: {StrategyId} {Leg} {OrderId}",
                    strategy.Id, leg, existing.OrderId);
                return;
            }
        }
        else if (strategy.Type == StrategyType.TrailingStop && !strategy.TrailingPeakPrice.HasValue)
        {
            // 交易所追踪单挂出即激活：追踪尚未激活（无峰值记录）时提前挂单会过早止损，
            // 仅保留客户端评估兜底，激活后（峰值首次落库）由周期对账补挂
            _liveOrderIds.TryRemove(legKey, out _);
            return;
        }

        var result = await _tradeExecutor.PlaceConditionOrderAsync(strategy, leg, quantityOverride, ct).ConfigureAwait(false);
        if (result.Success && result.Record != null)
        {
            _liveOrderIds[legKey] = result.Record.ExchangeOrderId.ToString();
            var updatedFingerprint = MergeLegFingerprint(
                strategy.ConditionOrderFingerprint, leg, expectedFingerprint);
            strategy.ConditionOrderFingerprint = updatedFingerprint;
            await _dataService
                .UpdateStrategyConditionOrderFingerprintAsync(strategy.Id, updatedFingerprint, ct)
                .ConfigureAwait(false);
        }
        else
        {
            // 挂新失败：清在途映射使客户端评估兜底保持激活。参数漂移路径此处旧单已撤，
            // 若保留旧映射会令 HasLiveOrder=true 而跳过客户端执行，产生最长一个对账周期的保护空窗
            _liveOrderIds.TryRemove(legKey, out _);
            _logger.LogWarning(
                "挂条件单失败，客户端评估保持兜底: {StrategyId} {Leg} {Error}",
                strategy.Id, leg, result.ErrorMessage);
        }
    }

    /// <summary>
    /// 某条腿成交后撤销同一策略的其余腿（OCO 语义）：止损成交后止盈单必须撤掉，
    /// 否则止盈单触发会变成反向开仓。
    /// </summary>
    /// <param name="symbol">策略交易对（撤单需要 symbol，由调用方从成交记录带入）。</param>
    /// <param name="filledOrderId">已成交腿的交易所订单 ID。</param>
    public async Task<bool> CancelSiblingLegsAsync(
        string strategyId, string symbol, long filledOrderId, CancellationToken ct = default)
    {
        var siblings = _liveOrderIds
            .Where(pair => pair.Key.StrategyId.Equals(strategyId, StringComparison.OrdinalIgnoreCase)
                           && pair.Value != filledOrderId.ToString())
            .ToList();
        if (siblings.Count == 0)
            return false;

        var exchangeClient = _exchangeClient;
        var cancelled = false;

        foreach (var (legKey, orderId) in siblings)
        {
            try
            {
                await exchangeClient.CancelOrderAsync(symbol, orderId, ct).ConfigureAwait(false);
                _liveOrderIds.TryRemove(legKey, out _);
                cancelled = true;
                _logger.LogInformation(
                    "OCO：{StrategyId} 的 {Leg} 腿已成交，撤销兄弟腿 {OrderId}",
                    strategyId, legKey.Leg, orderId);
            }
            catch (Exception ex)
            {
                // 撤兄弟腿失败不留映射：客户端评估兜底会在下一 tick 接管，
                // 比留下"以为已撤"的映射更安全
                _liveOrderIds.TryRemove(legKey, out _);
                _logger.LogWarning(ex,
                    "OCO 撤销兄弟腿失败: {StrategyId} {Leg} {OrderId}", strategyId, legKey.Leg, orderId);
            }
        }

        return cancelled;
    }

    private async Task ReconcileLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ReconcileInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await ReconcileSafeAsync().ConfigureAwait(false);
        }
    }
}
