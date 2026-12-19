using MarketAssistant.Applications.Charts;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Archive;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>
/// 战绩服务：把归档的实时分析信号放到日 K 上检验（只检验上线后真实发出的信号，不做大模型历史回放），
/// 汇总为协调分析师与各分析师的战绩；并把 AI 信号策略的影子战绩与实盘准入闸门的预检结论只读地摆出来。
/// 目前只检验虚拟币：A 股的涨跌停不可成交、复权与基准口径尚未落地，信号仍会被记录，等口径落地后即可回看。
/// </summary>
public partial class TrackRecordService(
    ReportArchiveService archive,
    [FromKeyedServices(MarketType.Crypto)] IKLineService klineService,
    TradingRuntimes runtimes,
    IMemoryCache cache,
    ILogger<TrackRecordService> logger)
{
    /// <summary>基准：同持有期的 BTC 持有。</summary>
    public const string BenchmarkSymbol = "BTCUSDT";

    private const int MaxCandles = 1000;

    private static readonly TimeSpan CandleCacheDuration = TimeSpan.FromMinutes(5);

    private sealed record CandleSeries(IReadOnlyList<KLineData> Candles, bool Failed);

    /// <summary>
    /// 某个虚拟币标的（币安交易对或链上代币）的综合评级战绩，供报告页引用；该标的没有带方向的综合评级信号时返回 null。
    /// </summary>
    public async Task<HitRateSummary?> GetSymbolRecordAsync(string assetCode, CancellationToken cancellationToken = default)
    {
        var symbol = CryptoAssetRef.Parse(assetCode).Key;
        var signals = KeepLatestPerDay(
                await archive.GetSignalsAsync(MarketType.Crypto, symbol, cancellationToken))
            .Where(signal => signal.IsCoordinator && signal.Direction is not null)
            .ToList();
        if (signals.Count == 0)
            return null;

        var (outcomes, _) = await EvaluateAsync(signals, DateTime.UtcNow, cancellationToken);
        return SignalStatistics.Summarize(outcomes);
    }

    /// <summary>
    /// 某个交易环境里全部 AI 信号策略的影子战绩与闸门预检。只读：不触碰策略、风控与实盘准入判定本身。
    /// </summary>
    public virtual async Task<IReadOnlyList<AiStrategyRecord>> GetAiStrategyRecordsAsync(
        TradingEnvironment environment,
        CancellationToken cancellationToken = default)
    {
        var runtime = runtimes.GetRuntime(environment);
        var strategies = await runtime.DataService.GetAllStrategiesAsync(cancellationToken);
        var records = new List<AiStrategyRecord>();
        foreach (var strategy in strategies.Where(strategy => LivePromotionGate.RequiresPromotion(strategy.Type)))
        {
            var shadow = await runtime.Performance.GetShadowAsync(strategy.Id, cancellationToken);
            var shadowMode = AISignalParams.TryFromJson(strategy.CustomParams, out var parameters)
                             && parameters is { ShadowMode: true };
            records.Add(new AiStrategyRecord(
                strategy.Symbol,
                strategy.Status,
                shadowMode,
                shadow,
                LivePromotionGate.Evaluate(shadow, shadowMode: false)));
        }

        return records;
    }

    /// <summary>
    /// 同一标的、同一来源、同一 UTC 日只认最后一份信号：同一天内反复分析的结论高度自相关，
    /// 全部计入会让一天的行情被重复计数。
    /// </summary>
    internal static List<SignalRecord> KeepLatestPerDay(IEnumerable<SignalRecord> signals) =>
        signals
            .GroupBy(signal => (signal.AssetCode, signal.Source, Day: signal.CreatedAt.Date))
            .Select(group => group.OrderBy(signal => signal.CreatedAt).ThenBy(signal => signal.ReportId).Last())
            .OrderBy(signal => signal.CreatedAt)
            .ThenBy(signal => signal.ReportId)
            .ToList();

    private async Task<(List<SignalOutcome> Outcomes, List<string> PriceFailures)> EvaluateAsync(
        IReadOnlyList<SignalRecord> signals,
        DateTime asOf,
        CancellationToken cancellationToken)
    {
        var directional = signals.Where(signal => signal.Direction is not null).ToList();
        if (directional.Count == 0)
            return ([], []);

        var symbols = directional.Select(signal => signal.AssetCode).Append(BenchmarkSymbol).Distinct().ToList();
        var series = await LoadSeriesAsync(symbols, cancellationToken);
        var benchmark = series[BenchmarkSymbol].Candles;

        var outcomes = directional
            .Select(signal => BacktestEngine.Evaluate(
                signal, signal.Direction!.Value, series[signal.AssetCode].Candles, benchmark, asOf))
            .ToList();
        var failures = series.Where(entry => entry.Value.Failed).Select(entry => entry.Key).ToList();
        return (outcomes, failures);
    }

    /// <summary>
    /// 并行取各标的日 K。单个标的失败只让它自己的信号变成"无行情"并记入失败清单，不拖垮其余标的。
    /// </summary>
    private async Task<Dictionary<string, CandleSeries>> LoadSeriesAsync(
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken)
    {
        var loaded = await Task.WhenAll(symbols.Select(async symbol =>
            (Symbol: symbol, Series: await LoadSeriesAsync(symbol, cancellationToken))));
        return loaded.ToDictionary(item => item.Symbol, item => item.Series);
    }

    private async Task<CandleSeries> LoadSeriesAsync(string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var candles = await cache.GetOrCreateAsync($"track-record:klines:{symbol}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CandleCacheDuration;
                return await klineService.GetKLineDataAsync(symbol, KLineType.Daily, MaxCandles);
            });
            cancellationToken.ThrowIfCancellationRequested();
            return new CandleSeries(candles!, Failed: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "战绩回测获取日 K 失败: {Symbol}", symbol);
            return new CandleSeries([], Failed: true);
        }
    }
}
