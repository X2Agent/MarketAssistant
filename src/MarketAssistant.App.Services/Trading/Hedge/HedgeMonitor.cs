using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Market;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>
/// 监控对一个持有中对冲组最近一次的实时读数。只在内存里：持仓、标记价、强平价都是交易所的事实，现取现用，不落库。
/// </summary>
/// <param name="UnrealizedPnlUsd">仍持有的各腿按当前标记价算的浮动盈亏（USDT，不含已实现盈亏、手续费与资金费）</param>
/// <param name="NetExposureUsd">两条腿数量之差折成的净敞口（USDT）：对冲完好时接近 0，一条腿没了就是另一条的名义本金</param>
/// <param name="MinLiquidationDistancePercent">各合约腿中距强平价最近的一个（%）；没有强平价时为 null</param>
/// <param name="CarryAnnualizedPercent">当前资金费毛年化（%，收取为正）：资金费类机会的核心收益，≤ 0 说明继续持有每一期都在付钱；尚未取到为 null</param>
public sealed record HedgeGroupSnapshot(
    decimal UnrealizedPnlUsd,
    decimal NetExposureUsd,
    decimal? MinLiquidationDistancePercent,
    decimal? CarryAnnualizedPercent)
{
    /// <summary>从对冲组与各腿的交易所读数算出快照（纯计算）。</summary>
    public static HedgeGroupSnapshot From(
        HedgeGroup group, IReadOnlyDictionary<int, LegReading> readings, decimal? carryAnnualizedPercent)
    {
        var held = group.Legs.Where(leg => readings.TryGetValue(leg.Index, out var reading) && reading.Exists).ToList();
        var unrealized = held.Sum(leg =>
            (readings[leg.Index].MarkPrice - leg.AveragePrice) * readings[leg.Index].Quantity * (leg.OpenSide == OrderSide.Buy ? 1 : -1));

        decimal QuantityOf(OrderSide side) => held.Where(leg => leg.OpenSide == side).Sum(leg => readings[leg.Index].Quantity);
        var marks = held.Select(leg => readings[leg.Index].MarkPrice).Where(price => price > 0).ToList();
        var netExposure = marks.Count == 0 ? 0m : Math.Abs(QuantityOf(OrderSide.Buy) - QuantityOf(OrderSide.Sell)) * marks.Average();

        var distances = held
            .Select(leg => readings[leg.Index])
            .Where(reading => reading.LiquidationPrice > 0 && reading.MarkPrice > 0)
            .Select(reading => Math.Abs(reading.MarkPrice - reading.LiquidationPrice) / reading.MarkPrice * 100m)
            .ToList();

        return new HedgeGroupSnapshot(
            unrealized, netExposure, distances.Count == 0 ? null : distances.Min(), carryAnnualizedPercent);
    }
}

/// <summary>
/// 对冲持有监控：每分钟收敛进程中断留下的中间态、对账每个持有中的组（腿还在不在交易所）、累加资金费，
/// 并在资金费方向反转时提示建议退出、两条腿数量失衡时提示净敞口失衡。与 <see cref="MarketMonitor"/> 同级、互不依赖——对冲组不要求任何环境有运行中的策略。
/// </summary>
/// <remarks>
/// <para>只提示、不动仓位：建议退出与净敞口失衡都是告警，平仓永远由用户在「对冲组」里确认（H8 自动退出未获批准）。</para>
/// <para>强平距离不另起一套告警：各环境已有 <see cref="LiquidationRiskEvaluator"/>，对冲腿也在它的评估范围内。
/// 它平时由环境监控器的行情 tick 驱动，所以这里只在「该环境的监控器没在运行」时代为触发，避免重复评估。</para>
/// DI 单例是惰性创建的，必须在应用启动时显式解析一次才会开始周期执行。
/// </remarks>
public sealed class HedgeMonitor : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>净敞口超过单腿名义本金的这个比例（%）就提示失衡。两腿数量由对齐保证相等，正常运行时净敞口恒为 0，留出余量只为不被尾数噪声误报。</summary>
    private const decimal ImbalanceThresholdPercent = 10m;

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);


    private readonly HedgeGroupService _service;
    private readonly TradingRuntimes _runtimes;
    private readonly CryptoDerivativesAggregator _derivatives;
    private readonly ILogger<HedgeMonitor> _logger;

    /// <summary>费率判断不必每分钟：公开的当期费率在一个结算周期内变化缓慢，且聚合器每次要请求全部场所。</summary>
    private readonly TimeSpan _adviceInterval;

    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<string> _adviceActive = [];
    private readonly HashSet<string> _imbalanceActive = [];
    private readonly Task _loopTask;

    private IReadOnlyDictionary<string, HedgeGroupSnapshot> _snapshots = new Dictionary<string, HedgeGroupSnapshot>();
    private HashSet<TradingEnvironment> _evaluatedEnvironments = [];
    private DateTimeOffset _lastAdviceCheck = DateTimeOffset.MinValue;

    public HedgeMonitor(
        HedgeGroupService service,
        TradingRuntimes runtimes,
        CryptoDerivativesAggregator derivatives,
        ILogger<HedgeMonitor> logger,
        TimeSpan? adviceInterval = null)
    {
        _service = service;
        _runtimes = runtimes;
        _derivatives = derivatives;
        _logger = logger;
        _adviceInterval = adviceInterval ?? TimeSpan.FromMinutes(10);

        _loopTask = Task.Run(() => BackgroundLoop.RunPeriodicAsync(
            "对冲持有监控", StartupDelay, Interval, RunOnceAsync, _logger, _cts.Token));
    }

    /// <summary>各持有中对冲组最近一次的实时读数，键为组 ID。</summary>
    public IReadOnlyDictionary<string, HedgeGroupSnapshot> Snapshots => _snapshots;

    /// <summary>快照更新后触发（后台线程），订阅方需自行切回 UI 线程。</summary>
    public event Action? SnapshotsChanged;

    /// <summary>
    /// 一轮监控。逐组隔离：一个组读不到交易所不能让其余组停止对账；
    /// 整轮的失败由 <see cref="BackgroundLoop"/> 记录并等下个周期。
    /// </summary>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        await _service.RecoverInterruptedAsync(ct).ConfigureAwait(false);

        var groupIds = (await _service.Repository.GetByStatesAsync(HedgeGroup.HeldStates, ct).ConfigureAwait(false))
            .Select(group => group.Id)
            .ToList();

        var now = DateTimeOffset.UtcNow;
        var checkAdvice = now - _lastAdviceCheck >= _adviceInterval;
        var liveByAsset = new Dictionary<string, CrossVenueDerivatives>(StringComparer.OrdinalIgnoreCase);
        var snapshots = new Dictionary<string, HedgeGroupSnapshot>();
        var liveEnvironments = new HashSet<TradingEnvironment>();

        foreach (var groupId in groupIds)
        {
            try
            {
                var maintenance = await _service.MaintainAsync(groupId, ct).ConfigureAwait(false);
                if (maintenance is null)
                {
                    // 正在被开仓 / 平仓流程占用，这一轮跳过，沿用上一轮读数
                    if (_snapshots.TryGetValue(groupId, out var previous))
                        snapshots[groupId] = previous;
                    continue;
                }

                var group = maintenance.Group;
                if (!group.IsHeld)
                    continue;

                foreach (var leg in group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open && leg.Environment.IsFutures))
                    liveEnvironments.Add(leg.Environment);

                var carry = _snapshots.GetValueOrDefault(groupId)?.CarryAnnualizedPercent;
                if (checkAdvice && group.State == HedgeState.Open)
                    carry = await EvaluateExitAdviceAsync(group, liveByAsset, carry, ct).ConfigureAwait(false);

                var snapshot = HedgeGroupSnapshot.From(group, maintenance.Readings, carry);
                snapshots[groupId] = snapshot;
                await EvaluateImbalanceAsync(group, snapshot, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "对冲组监控失败，下一轮重试: {GroupId}", groupId);
                if (_snapshots.TryGetValue(groupId, out var previous))
                    snapshots[groupId] = previous;
            }
        }

        if (checkAdvice)
            _lastAdviceCheck = now;

        _adviceActive.RemoveWhere(id => !snapshots.ContainsKey(id));
        _imbalanceActive.RemoveWhere(id => !snapshots.ContainsKey(id));
        await EvaluateLiquidationAsync(liveEnvironments, ct).ConfigureAwait(false);

        _snapshots = snapshots;
        SnapshotsChanged?.Invoke();
    }

    /// <summary>
    /// 比较当前资金费毛年化与 0：转负（或利差消失）才建议退出。开仓时的成本已是沉没成本，继续持有的收益只要为正就胜过现在平仓，
    /// 所以这里不拿雷达的「净年化阈值」比。取不到行情时既不告警也不解除：不知道，不能当作没有变化。
    /// </summary>
    private async Task<decimal?> EvaluateExitAdviceAsync(
        HedgeGroup group, Dictionary<string, CrossVenueDerivatives> liveByAsset, decimal? previous, CancellationToken ct)
    {
        if (!liveByAsset.TryGetValue(group.BaseAsset, out var live))
        {
            live = await _derivatives.GetAsync(group.BaseAsset, ct).ConfigureAwait(false);
            liveByAsset[group.BaseAsset] = live;
        }

        var carry = CarryAnnualizedPercent(group, live);
        if (carry is null)
            return previous;

        var isActive = _adviceActive.Contains(group.Id);
        if (carry <= 0 && !isActive)
        {
            await _service.RaiseExitAdviceAsync(
                group,
                $"{HedgeGroupService.Describe(group)}：当前资金费年化 {carry:+0.0;-0.0;0.0}%，已不再有利差，继续持有每一期都在付资金费。" +
                "建议在「对冲组」里确认后平仓。", ct).ConfigureAwait(false);
            _adviceActive.Add(group.Id);
        }
        else if (carry > 0 && isActive)
        {
            await _service.ClearExitAdviceAsync(group, ct).ConfigureAwait(false);
            _adviceActive.Remove(group.Id);
        }

        return carry;
    }

    /// <summary>
    /// 净敞口超过单腿名义本金的 <see cref="ImbalanceThresholdPercent"/>% 时提示：一条腿被部分强平、手动减仓或在交易所被别的订单动过，
    /// 两条腿都还在，孤腿检测不会触发，对冲却已变成部分单边敞口。只提示、不动仓位；回到阈值内才解除，期间不重复告警。
    /// 整条腿没了的孤腿由孤腿告警负责，这里只看仍是「持有中」的组（孤腿的净敞口恒等于剩下那条腿，再提示只是重复）。
    /// </summary>
    private async Task EvaluateImbalanceAsync(HedgeGroup group, HedgeGroupSnapshot snapshot, CancellationToken ct)
    {
        var imbalancePercent = snapshot.NetExposureUsd / group.NotionalUsd * 100m;
        var imbalanced = group.State == HedgeState.Open && imbalancePercent > ImbalanceThresholdPercent;
        var isActive = _imbalanceActive.Contains(group.Id);
        if (imbalanced && !isActive)
        {
            await _service.RaiseImbalanceAsync(
                group,
                $"{HedgeGroupService.Describe(group)}：两条腿的数量已不再相等，净敞口约 {snapshot.NetExposureUsd:N0} USDT" +
                $"（单腿名义本金的 {imbalancePercent:F0}%），对冲正在变成单边价格风险。请核对两个交易所的持仓，需要时在「对冲组」里平仓。", ct).ConfigureAwait(false);
            _imbalanceActive.Add(group.Id);
        }
        else if (!imbalanced && isActive)
        {
            await _service.ClearImbalanceAsync(group, ct).ConfigureAwait(false);
            _imbalanceActive.Remove(group.Id);
        }
    }

    /// <summary>
    /// 当前资金费毛年化（%，收取为正）：做空的永续腿收资金费，做多的永续腿付资金费，现货腿没有资金费。
    /// 任一合约腿所在场所取不到费率时返回 null。
    /// </summary>
    internal static decimal? CarryAnnualizedPercent(HedgeGroup group, CrossVenueDerivatives live)
    {
        decimal? AnnualizedOf(HedgeLeg leg) => live.Venues
            .FirstOrDefault(quote => quote.Venue == DerivativesVenues.Of(leg.Environment.Venue) && quote.Status == VenueDataStatus.Available)
            ?.AnnualizedFundingPercent;

        var shortLeg = group.Legs.First(leg => leg.OpenSide == OrderSide.Sell);
        var longLeg = group.Legs.First(leg => leg.OpenSide == OrderSide.Buy);
        var income = AnnualizedOf(shortLeg);
        if (income is null || !longLeg.Environment.IsFutures)
            return income;

        return income - AnnualizedOf(longLeg);
    }

    /// <summary>
    /// 代为触发没有环境监控器驱动的环境的强平距离评估。上一轮评估过、这一轮已不再持有对冲腿的环境再评估一次，
    /// 评估器见到持仓已平才会解除它登记过的联动门——否则最后一次的强平告警会一直挡着该标的的下单确认。
    /// </summary>
    private async Task EvaluateLiquidationAsync(HashSet<TradingEnvironment> liveEnvironments, CancellationToken ct)
    {
        foreach (var environment in liveEnvironments.Union(_evaluatedEnvironments))
        {
            var runtime = _runtimes.GetRuntime(environment);
            if (!runtime.Monitor.IsRunning)
                await runtime.Liquidation.EvaluateSafeAsync(ct).ConfigureAwait(false);
        }

        _evaluatedEnvironments = liveEnvironments;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loopTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "对冲持有监控停止异常（已忽略）");
        }

        _cts.Dispose();
    }
}
