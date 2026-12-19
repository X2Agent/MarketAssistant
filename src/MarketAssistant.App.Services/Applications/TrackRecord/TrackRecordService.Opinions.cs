using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.TrackRecord;

public partial class TrackRecordService
{
    /// <summary>以该报告实际保存的信号复盘，不把后续报告或行情补写为历史快照。</summary>
    public async Task<List<SignalReview>> ReviewOpinionAsync(long reportId, CancellationToken cancellationToken = default)
    {
        var signals = await archive.GetSignalsForReportAsync(reportId, cancellationToken);
        if (signals.Count == 0)
            return [];

        var ordered = signals.OrderByDescending(signal => signal.IsCoordinator).ThenBy(signal => signal.Source).ToList();
        var first = ordered[0];
        if (first.MarketType is null)
            return ordered.Select(signal => Describe(signal, SignalReviewStatus.UnknownMarket, "归档未记录市场，无法选择行情口径。")).ToList();
        if (first.MarketType != MarketType.Crypto)
            return ordered.Select(signal => Describe(signal, SignalReviewStatus.UnsupportedMarket, "A 股复权、涨跌停与基准口径尚未启用；仅保留当时判断。")).ToList();

        var isDex = CryptoAssetRef.IsChainToken(first.AssetCode);
        var asOf = DateTime.UtcNow;
        var symbols = isDex ? new[] { first.AssetCode } : new[] { first.AssetCode, BenchmarkSymbol }.Distinct().ToArray();
        var hasDirection = ordered.Any(signal => signal.Direction is not null);
        var series = hasDirection ? await LoadSeriesAsync(symbols, cancellationToken) : null;
        return ordered.Select(signal =>
        {
            if (signal.Direction is not { } direction)
                return Describe(signal, SignalReviewStatus.NoDirection, "归档信号没有可评估的方向断言。");

            var prices = series![first.AssetCode];
            var candles = prices.Candles.TakeWhile(candle => candle.Timestamp <= asOf).ToArray();
            if (isDex)
            {
                var completeness = prices.Failed ? "主池行情读取失败。" : HasSignalDay(candles, signal)
                    ? (candles.Any(candle => candle.Timestamp > signal.CreatedAt) ? "主池行情覆盖信号日，并有后续日 K。" : "主池行情覆盖信号日，尚无后续日 K。")
                    : "主池行情未覆盖信号日。";
                return Describe(signal, SignalReviewStatus.IncomparableDex, $"{completeness} 未计入 DEX 实际费用与滑点，不生成可比收益。");
            }

            if (prices.Failed)
                return Describe(signal, SignalReviewStatus.PriceFailed, "该标的日 K 加载失败，可重试；不是无行情。");
            if (!HasSignalDay(candles, signal))
                return Describe(signal, SignalReviewStatus.NoPriceData, "日 K 不覆盖归档信号发出的 UTC 当日，无法确认入场。");

            var benchmark = series[BenchmarkSymbol];
            var completedBenchmark = benchmark.Candles.TakeWhile(candle => candle.Timestamp.AddDays(1) <= asOf).ToArray();
            var outcome = BacktestEngine.Evaluate(signal, direction, candles, completedBenchmark, asOf);
            var firstExpected = signal.CreatedAt.Date.AddDays(1);
            var latestNeeded = outcome.ExitTime ?? (asOf.Date < firstExpected.AddDays(BacktestEngine.HoldingDays(signal.EffectiveHorizon) - 1)
                ? asOf.Date
                : firstExpected.AddDays(BacktestEngine.HoldingDays(signal.EffectiveHorizon) - 1));
            var available = candles.Count(candle => candle.Timestamp >= firstExpected && candle.Timestamp <= latestNeeded);
            if (available < (latestNeeded - firstExpected).Days + 1)
                return Describe(signal, SignalReviewStatus.NoPriceData, "评估区间缺日 K，不能跳过缺失日期确认入场或出场。");

            return outcome.Status switch
            {
                SignalOutcomeStatus.Settled => Describe(signal, SignalReviewStatus.Settled,
                    outcome.BenchmarkReturn.HasValue ? "按同一窗口的 BTC 持有基准。" : benchmark.Failed
                        ? "BTC 基准读取失败，无法比较。" : "BTC 基准缺少对应已收盘日 K，无法比较。", outcome),
                SignalOutcomeStatus.Pending => Describe(signal, SignalReviewStatus.Pending,
                    outcome.EntryPrice.HasValue ? "尚未触发退出，持有期未结束。" : "下一根日 K 尚未开盘。", outcome),
                _ => Describe(signal, SignalReviewStatus.NoPriceData, "行情不能覆盖评估区间。")
            };
        }).ToList();
    }

    private static bool HasSignalDay(IReadOnlyList<KLineData> candles, SignalRecord signal) =>
        candles.Any(candle => candle.Timestamp.Date == signal.CreatedAt.Date);

    private static SignalReview Describe(SignalRecord signal, SignalReviewStatus status, string explanation, SignalOutcome? outcome = null) =>
        new(signal.Source, signal.Direction, status, signal, outcome, explanation);
}
