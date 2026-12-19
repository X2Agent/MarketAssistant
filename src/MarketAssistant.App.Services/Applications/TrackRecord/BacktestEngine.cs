using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Charts.Models;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>信号的检验状态。</summary>
public enum SignalOutcomeStatus
{
    /// <summary>已出场（持有期满、触及目标价或止损），有净收益。</summary>
    Settled,

    /// <summary>尚未入场（下一根日 K 还没开）或仍在持有期内且没有触发目标价 / 止损。</summary>
    Pending,

    /// <summary>行情不覆盖信号发出的那一天（信号早于行情窗口，或没有行情），无法确认入场价。</summary>
    NoPriceData
}

/// <summary>出场原因。</summary>
public enum SignalExitReason
{
    HoldingPeriodEnd,
    TargetHit,
    StopLossHit
}

/// <summary>
/// 一条信号的检验结果。价格为入场 / 出场的原始价（未含滑点），净收益为小数（0.05 即 5%）。
/// </summary>
/// <param name="HadTarget">信号带有可用目标价（方向正确一侧），用于目标价达成率。</param>
public sealed record SignalOutcome(
    SignalOutcomeStatus Status,
    SignalExitReason? ExitReason,
    DateTime? EntryTime,
    decimal? EntryPrice,
    DateTime? ExitTime,
    decimal? ExitPrice,
    decimal? NetReturn,
    decimal? BenchmarkReturn,
    bool HadTarget)
{
    /// <summary>净收益大于 0 即命中；未出场的信号没有对错。</summary>
    public bool? IsHit => Status == SignalOutcomeStatus.Settled ? NetReturn > 0 : null;

    /// <summary>相对基准（BTC 持有）的超额收益；任一方缺失时无定义。</summary>
    public decimal? ExcessReturn => NetReturn - BenchmarkReturn;

    /// <summary>目标价是否在出场前被触及；没有目标价或尚未出场时无定义。</summary>
    public bool? TargetReached => HadTarget && Status == SignalOutcomeStatus.Settled
        ? ExitReason == SignalExitReason.TargetHit
        : null;
}

/// <summary>
/// 回测引擎：把一条信号放到日 K 上检验。纯静态、无 IO、无时钟依赖（当前时刻由调用方传入），
/// 同一输入永远得到同一输出；对齐、成交、收益规则全部集中在这里，口径见 docs/backtest-metrics.md。
/// </summary>
public static class BacktestEngine
{
    /// <summary>单边手续费（币安 taker 0.1%）。</summary>
    public const decimal FeeRate = 0.001m;

    /// <summary>单边滑点（按名义金额 0.05%）。</summary>
    public const decimal SlippageRate = 0.0005m;

    private static readonly TimeSpan CandleSpan = TimeSpan.FromDays(1);

    /// <summary>短期 / 中期 / 长期对应的持有天数（虚拟币 7×24，按自然日计）。</summary>
    public static int HoldingDays(Duration horizon) => horizon switch
    {
        Duration.ShortTerm => 5,
        Duration.MediumTerm => 20,
        Duration.LongTerm => 60,
        _ => throw new ArgumentOutOfRangeException(nameof(horizon), horizon, null)
    };

    /// <summary>
    /// 检验一条信号：入场取信号发出之后的第一根日 K 开盘价（防止使用信号时刻之前不可成交的价格），
    /// 持有到周期末根日 K 收盘；持有期内止损或目标价先被触及则按该价出场，同一根 K 线两者都触及时按止损算。
    /// </summary>
    /// <param name="candles">标的日 K（升序，时间戳为 UTC 日开盘时刻）。</param>
    /// <param name="benchmarkCandles">基准（BTC）日 K，缺失对应日期时该信号不计超额。</param>
    /// <param name="asOfUtc">当前时刻，用于判断最后一根 K 线是否已收盘。</param>
    public static SignalOutcome Evaluate(
        SignalRecord signal,
        SignalDirection direction,
        IReadOnlyList<KLineData> candles,
        IReadOnlyList<KLineData> benchmarkCandles,
        DateTime asOfUtc)
    {
        // 行情必须覆盖信号发出的那一天，否则无法确认"下一根日 K"确实是入场 K 线
        if (candles.Count == 0 || candles[0].Timestamp > signal.CreatedAt)
            return Unsettled(SignalOutcomeStatus.NoPriceData, hadTarget: false);

        var entryIndex = FindFirstCandleAfter(candles, signal.CreatedAt);
        if (entryIndex < 0)
            return Unsettled(SignalOutcomeStatus.Pending, hadTarget: false);

        var entryCandle = candles[entryIndex];
        var entryPrice = entryCandle.Open;
        var target = UsableTarget(signal.TargetPrice, direction, entryPrice);
        var stop = UsableStop(signal.StopLossPrice, direction, entryPrice);
        var hadTarget = target is not null;

        var lastIndex = entryIndex + HoldingDays(signal.EffectiveHorizon) - 1;
        var scanEnd = Math.Min(lastIndex, candles.Count - 1);

        for (var index = entryIndex; index <= scanEnd; index++)
        {
            var candle = candles[index];
            if (stop is { } stopPrice && Touches(direction, candle, stopPrice, isStop: true))
                return Settle(direction, entryCandle, candle, stopPrice, SignalExitReason.StopLossHit, benchmarkCandles, hadTarget);

            if (target is { } targetPrice && Touches(direction, candle, targetPrice, isStop: false))
                return Settle(direction, entryCandle, candle, targetPrice, SignalExitReason.TargetHit, benchmarkCandles, hadTarget);
        }

        var windowFinished = scanEnd == lastIndex && candles[lastIndex].Timestamp + CandleSpan <= asOfUtc;
        if (!windowFinished)
        {
            return Unsettled(SignalOutcomeStatus.Pending, hadTarget) with
            {
                EntryTime = entryCandle.Timestamp,
                EntryPrice = entryPrice
            };
        }

        var lastCandle = candles[lastIndex];
        return Settle(direction, entryCandle, lastCandle, lastCandle.Close, SignalExitReason.HoldingPeriodEnd, benchmarkCandles, hadTarget);
    }

    private static int FindFirstCandleAfter(IReadOnlyList<KLineData> candles, DateTime moment)
    {
        for (var index = 0; index < candles.Count; index++)
        {
            if (candles[index].Timestamp > moment)
                return index;
        }

        return -1;
    }

    /// <summary>目标价必须在盈利一侧；LLM 给出的反向目标价没有检验意义，直接忽略。</summary>
    private static decimal? UsableTarget(decimal? target, SignalDirection direction, decimal entryPrice) =>
        target is { } value && (direction == SignalDirection.Long ? value > entryPrice : value > 0 && value < entryPrice)
            ? value
            : null;

    /// <summary>止损价必须在亏损一侧；反向止损会在入场瞬间触发，同样视为无效输入。</summary>
    private static decimal? UsableStop(decimal? stop, SignalDirection direction, decimal entryPrice) =>
        stop is { } value && (direction == SignalDirection.Long ? value > 0 && value < entryPrice : value > entryPrice)
            ? value
            : null;

    private static bool Touches(SignalDirection direction, KLineData candle, decimal price, bool isStop) =>
        (direction, isStop) switch
        {
            (SignalDirection.Long, true) => candle.Low <= price,
            (SignalDirection.Long, false) => candle.High >= price,
            (SignalDirection.Short, true) => candle.High >= price,
            _ => candle.Low <= price
        };

    private static SignalOutcome Settle(
        SignalDirection direction,
        KLineData entryCandle,
        KLineData exitCandle,
        decimal exitPrice,
        SignalExitReason exitReason,
        IReadOnlyList<KLineData> benchmarkCandles,
        bool hadTarget)
    {
        var entryPrice = entryCandle.Open;
        var isLong = direction == SignalDirection.Long;
        var entryFill = isLong ? entryPrice * (1 + SlippageRate) : entryPrice * (1 - SlippageRate);
        var exitFill = isLong ? exitPrice * (1 - SlippageRate) : exitPrice * (1 + SlippageRate);
        var grossReturn = isLong ? (exitFill - entryFill) / entryFill : (entryFill - exitFill) / entryFill;

        return new SignalOutcome(
            SignalOutcomeStatus.Settled,
            exitReason,
            entryCandle.Timestamp,
            entryPrice,
            exitCandle.Timestamp,
            exitPrice,
            grossReturn - 2 * FeeRate,
            BenchmarkReturn(benchmarkCandles, entryCandle.Timestamp, exitCandle.Timestamp),
            hadTarget);
    }

    /// <summary>基准（持有）收益：入场日开盘到出场日收盘，毛收益、不扣费用；任一日期缺行情则无定义。</summary>
    private static decimal? BenchmarkReturn(IReadOnlyList<KLineData> benchmarkCandles, DateTime entryTime, DateTime exitTime)
    {
        var entry = benchmarkCandles.FirstOrDefault(candle => candle.Timestamp == entryTime);
        var exit = benchmarkCandles.FirstOrDefault(candle => candle.Timestamp == exitTime);
        return entry is { Open: > 0 } && exit is not null
            ? (exit.Close - entry.Open) / entry.Open
            : null;
    }

    private static SignalOutcome Unsettled(SignalOutcomeStatus status, bool hadTarget) =>
        new(status, null, null, null, null, null, null, null, hadTarget);
}
