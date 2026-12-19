using System.Collections.Concurrent;
using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Charts;
using MarketAssistant.Applications.Charts.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Archive;
using MarketAssistant.Services.Trading;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;
using TestMarketAssistant.Trading;

namespace TestMarketAssistant.Application;

/// <summary>
/// 可预设数据、可按标的注入失败的日 K 服务；并发请求安全（战绩服务会并行取各标的）。
/// </summary>
internal sealed class FakeKLineService : IKLineService
{
    private readonly ConcurrentBag<string> _requests = [];

    public Dictionary<string, List<KLineData>> Series { get; } = [];

    public HashSet<string> Failing { get; } = [];

    public IReadOnlyCollection<string> Requests => _requests;

    public Task<List<KLineData>> GetKLineDataAsync(string code, KLineType kLineType, int count = 250)
    {
        _requests.Add(code);
        if (Failing.Contains(code))
            throw new HttpRequestException($"行情接口失败: {code}");

        return Task.FromResult(Series.TryGetValue(code, out var candles) ? candles : []);
    }
}

/// <summary>
/// 战绩相关测试共用的夹具：临时目录里的真实归档库 + 假日 K + 真实的 <see cref="TrackRecordService"/>，
/// 以及临时目录里的真实雷达机会战绩库 + 假的已结算资金费来源。不触碰开发者本机的 market.db。
/// </summary>
internal sealed class TrackRecordHarness : IDisposable
{
    /// <summary>信号全部发生在很久以前，所有持有期都已走完，结果不依赖运行测试的日期。</summary>
    public static readonly DateTime Day0 = new(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TemporaryDirectory _directory = new();

    public TrackRecordHarness()
    {
        ArchivePath = Path.Combine(_directory.Path, "market.db");
        Archive = new ReportArchiveService(NullLogger<ReportArchiveService>.Instance, ArchivePath);
        TradingData = new Mock<TradingDataService>(TradingRuntimeTestKit.TestEnvironment, NullLogger<TradingDataService>.Instance);
        TradingData
            .Setup(service => service.GetAllStrategiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Shadow = new Mock<ShadowTradingService>(null!, NullLogger<ShadowTradingService>.Instance);
        Shadow
            .Setup(service => service.LoadAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var runtime = TradingRuntimeTestKit.CreateRuntime(
            TradingRuntimeTestKit.TestEnvironment,
            dataService: TradingData.Object,
            performance: new StrategyPerformanceService(TradingData.Object, Shadow.Object));
        Service = new TrackRecordService(
            Archive,
            KLines,
            TradingRuntimeTestKit.CreateRuntimes(runtime).Object,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<TrackRecordService>.Instance);
        RadarRecords = new RadarRecordService(NullLogger<RadarRecordService>.Instance, RadarFunding, RadarPath);
    }

    /// <summary>归档库文件路径；归档服务首次使用时才会打开它，测试可在此之前把它弄坏来模拟读取失败。</summary>
    public string ArchivePath { get; }

    /// <summary>雷达机会战绩库文件路径，与归档库分开，测试可单独把它弄坏。</summary>
    public string RadarPath => Path.Combine(_directory.Path, "radar.db");

    public FakeSettledFundingSource RadarFunding { get; } = new();

    public RadarRecordService RadarRecords { get; }

    public ReportArchiveService Archive { get; }

    public FakeKLineService KLines { get; } = new();

    public Mock<TradingDataService> TradingData { get; }

    public Mock<ShadowTradingService> Shadow { get; }

    public TrackRecordService Service { get; }

    /// <summary>每天涨 1：开收盘同价，从 100 起，覆盖信号之后足够长的区间。</summary>
    public static List<KLineData> RisingSeries(int days = 60) =>
    [
        .. Enumerable.Range(0, days).Select(day =>
        {
            var price = 100m + day;
            return new KLineData
            {
                Timestamp = DateTime.SpecifyKind(Day0.AddDays(day), DateTimeKind.Unspecified),
                Open = price,
                High = price,
                Low = price,
                Close = price
            };
        })
    ];

    public static List<AnalystSignalSnapshot> TwoAnalysts() =>
    [
        new AnalystSignalSnapshot { AnalystName = AnalystNames.Technical, Rating = InvestmentRating.Buy, Confidence = 70f },
        new AnalystSignalSnapshot { AnalystName = AnalystNames.Sentiment, Rating = InvestmentRating.Sell, Confidence = 55f }
    ];

    public Task SeedAsync(
        string symbol,
        DateTime createdAt,
        InvestmentRating rating = InvestmentRating.Buy,
        List<AnalystSignalSnapshot>? analystSignals = null) =>
        Archive.SaveAsync(new MarketAnalysisReport
        {
            AssetSymbol = symbol,
            MarketType = MarketType.Crypto,
            CreatedAt = createdAt,
            CoordinatorResult = new CoordinatorResult
            {
                InvestmentRating = rating,
                ConfidencePercentage = 75f,
                TimeHorizon = Duration.ShortTerm
            },
            AnalystSignals = analystSignals ?? []
        });

    public void Dispose()
    {
        _directory.Dispose();
    }
}
