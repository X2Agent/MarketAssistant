using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Application;

/// <summary>
/// 报告到扁平信号行的拆解口径，以及信号方向 / 目标价的推断规则。
/// </summary>
[TestClass]
public sealed class SignalFlattenerTest
{
    private static MarketAnalysisReport CreateReport(
        string symbol = "BTCUSDT",
        MarketType? market = MarketType.Crypto,
        DateTime? createdAt = null,
        List<AnalystSignalSnapshot>? analystSignals = null) =>
        new()
        {
            AssetSymbol = symbol,
            MarketType = market,
            CreatedAt = createdAt ?? new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
            CoordinatorResult = new CoordinatorResult
            {
                InvestmentRating = InvestmentRating.Buy,
                ConfidencePercentage = 72f,
                TimeHorizon = Duration.MediumTerm,
                TargetPriceValue = 120.5m
            },
            AnalystSignals = analystSignals ?? []
        };

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_ShouldProduceCoordinatorRowFirstWithCoordinatorFields()
    {
        var signals = SignalFlattener.Flatten(CreateReport(), reportId: 42);

        var coordinator = signals[0];
        Assert.AreEqual(42L, coordinator.ReportId);
        Assert.IsTrue(coordinator.IsCoordinator);
        Assert.AreEqual(InvestmentRating.Buy, coordinator.Rating);
        Assert.AreEqual(72f, coordinator.Confidence);
        Assert.AreEqual(Duration.MediumTerm, coordinator.Horizon);
        Assert.AreEqual(Duration.MediumTerm, coordinator.ReportHorizon);
        Assert.AreEqual(120.5m, coordinator.TargetPrice);
        Assert.IsNull(coordinator.StopLossPrice);
        Assert.AreEqual(MarketType.Crypto, coordinator.MarketType);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_CoordinatorWithoutConfidence_ShouldStoreNullInsteadOfZero()
    {
        var report = CreateReport();
        report.CoordinatorResult.ConfidencePercentage = 0f;

        Assert.IsNull(SignalFlattener.Flatten(report, 1)[0].Confidence, "0 表示模型没给，不是'0% 把握'");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_ShouldAddOneRowPerAnalystSnapshotAndKeepMissingFieldsNull()
    {
        var report = CreateReport(analystSignals:
        [
            new AnalystSignalSnapshot
            {
                AnalystName = AnalystNames.Technical,
                Rating = InvestmentRating.Sell,
                Operation = OperationRecommendation.Sell,
                Confidence = 65f,
                Horizon = Duration.ShortTerm,
                TargetPriceLow = 90m,
                TargetPriceHigh = 100m,
                StopLossPrice = 130m
            },
            new AnalystSignalSnapshot { AnalystName = AnalystNames.Sentiment, Operation = OperationRecommendation.Buy }
        ]);

        var signals = SignalFlattener.Flatten(report, 7);

        Assert.HasCount(3, signals);
        var technical = signals[1];
        Assert.AreEqual(AnalystNames.Technical, technical.Source);
        Assert.AreEqual(InvestmentRating.Sell, technical.Rating);
        Assert.AreEqual(Duration.ShortTerm, technical.Horizon);
        Assert.AreEqual(Duration.MediumTerm, technical.ReportHorizon, "分析师周期缺失时回落到同一份报告里协调分析师的周期");
        Assert.AreEqual(95m, technical.TargetPrice, "目标价取区间中值");
        Assert.AreEqual(130m, technical.StopLossPrice);

        var sentiment = signals[2];
        Assert.IsNull(sentiment.Rating);
        Assert.IsNull(sentiment.Confidence);
        Assert.IsNull(sentiment.Horizon, "缺失的周期保持 null，不做推断填充");
        Assert.AreEqual(Duration.MediumTerm, sentiment.EffectiveHorizon);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("btc/usdt", "BTCUSDT")]
    [DataRow("BTC", "BTCUSDT")]
    [DataRow("crypto.eth", "ETHUSDT")]
    [DataRow("SOLUSDT", "SOLUSDT")]
    public void Flatten_CryptoSymbol_ShouldBeCanonicalizedToTradingPair(string symbol, string expected)
    {
        Assert.AreEqual(expected, SignalFlattener.Flatten(CreateReport(symbol), 1)[0].AssetCode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_ChainToken_ShouldUseTheCanonicalKeyForEveryRow()
    {
        var report = CreateReport(
            "Ethereum:0x6982508145454CE325DDBE47A25D4EC3D2311933",
            analystSignals: [new AnalystSignalSnapshot { AnalystName = AnalystNames.Technical, Rating = InvestmentRating.Buy }]);

        var signals = SignalFlattener.Flatten(report, 1);

        // 链名与 EVM 地址大小写归一，同一个代币的不同写法合并为同一标的；不会被当成币安交易对改写
        Assert.HasCount(2, signals);
        Assert.IsTrue(signals.All(signal => signal.AssetCode == "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_SolanaChainToken_ShouldKeepTheMintCase()
    {
        const string key = "solana:DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263";

        Assert.AreEqual(key, SignalFlattener.Flatten(CreateReport(key), 1)[0].AssetCode, "Solana 地址区分大小写，改写会指向另一个账户");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_NonCryptoOrUnknownMarket_ShouldKeepSymbolAsIs()
    {
        Assert.AreEqual("600519", SignalFlattener.Flatten(CreateReport("600519", MarketType.AShare), 1)[0].AssetCode);

        // 市场未知的历史报告：即使代码长得像币也不得推断，更不能改写
        var unknown = SignalFlattener.Flatten(CreateReport("BTC", market: null), 1)[0];
        Assert.AreEqual("BTC", unknown.AssetCode);
        Assert.IsNull(unknown.MarketType);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Flatten_ShouldNormalizeCreatedAtToUtc()
    {
        var local = new DateTime(2026, 11, 1, 18, 0, 0, DateTimeKind.Local);

        var createdAt = SignalFlattener.Flatten(CreateReport(createdAt: local), 1)[0].CreatedAt;

        Assert.AreEqual(DateTimeKind.Utc, createdAt.Kind);
        Assert.AreEqual(local.ToUniversalTime(), createdAt);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(InvestmentRating.StrongBuy, SignalDirection.Long)]
    [DataRow(InvestmentRating.Buy, SignalDirection.Long)]
    [DataRow(InvestmentRating.Reduce, SignalDirection.Short)]
    [DataRow(InvestmentRating.Sell, SignalDirection.Short)]
    [DataRow(InvestmentRating.StrongSell, SignalDirection.Short)]
    public void Direction_ShouldMapRating(InvestmentRating rating, SignalDirection expected)
    {
        Assert.AreEqual(expected, CreateSignal(rating: rating).Direction);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Direction_Hold_ShouldHaveNoDirectionEvenWithOperation()
    {
        // 持有是明确的"无方向"，不能因为同时给了操作建议就回落成多空
        Assert.IsNull(CreateSignal(rating: InvestmentRating.Hold, operation: OperationRecommendation.Buy).Direction);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Direction_WithoutRating_ShouldFallBackToOperation()
    {
        Assert.AreEqual(SignalDirection.Long, CreateSignal(operation: OperationRecommendation.Buy).Direction);
        Assert.AreEqual(SignalDirection.Short, CreateSignal(operation: OperationRecommendation.Sell).Direction);
        Assert.IsNull(CreateSignal(operation: OperationRecommendation.Hold).Direction);
        Assert.IsNull(CreateSignal().Direction);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Direction_RatingTakesPrecedenceOverOperation()
    {
        Assert.AreEqual(
            SignalDirection.Short,
            CreateSignal(rating: InvestmentRating.Sell, operation: OperationRecommendation.Buy).Direction);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void TargetPrice_ShouldUseMidpointOrTheSingleBound()
    {
        Assert.AreEqual(95m, CreateSignal(low: 90m, high: 100m).TargetPrice);
        Assert.AreEqual(90m, CreateSignal(low: 90m).TargetPrice);
        Assert.AreEqual(100m, CreateSignal(high: 100m).TargetPrice);
        Assert.IsNull(CreateSignal().TargetPrice);
    }

    private static SignalRecord CreateSignal(
        InvestmentRating? rating = null,
        OperationRecommendation? operation = null,
        decimal? low = null,
        decimal? high = null) =>
        new(
            ReportId: 1,
            AssetCode: "BTCUSDT",
            MarketType: MarketType.Crypto,
            CreatedAt: DateTime.UtcNow,
            Source: AnalystNames.Technical,
            Rating: rating,
            Operation: operation,
            Confidence: null,
            Horizon: null,
            ReportHorizon: Duration.ShortTerm,
            TargetPriceLow: low,
            TargetPriceHigh: high,
            StopLossPrice: null);
}
