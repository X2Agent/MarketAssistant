using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 雷达机会到对冲计划的翻译：两条腿必须落在已配置的环境里，且同为实盘或同为测试环境；
/// 千倍合约不做单位换算，只观察；可执行范围随已配置环境变化，新增场所不用改本类。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HedgePlannerTest
{
    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.LiveFutures);
    private static readonly TradingEnvironment BinanceFuturesTestnet = new(TradingVenue.Binance, TradingMode.FuturesTestnet);
    private static readonly TradingEnvironment BinanceSpot = new(TradingVenue.Binance, TradingMode.LiveSpot);
    private static readonly TradingEnvironment BinanceSpotDemo = new(TradingVenue.Binance, TradingMode.SpotDemo);
    private static readonly TradingEnvironment OkxFutures = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment OkxFuturesTestnet = new(TradingVenue.Okx, TradingMode.FuturesTestnet);
    private static readonly TradingEnvironment HyperliquidFutures = new(TradingVenue.Hyperliquid, TradingMode.LiveFutures);

    private static HedgePlanner CreatePlanner(params TradingEnvironment[] configured)
    {
        var runtimes = new Mock<TradingRuntimes>();
        runtimes.SetupGet(r => r.ConfiguredEnvironments).Returns(configured);
        return new HedgePlanner(runtimes.Object);
    }

    private static ArbitrageOpportunity Opportunity(
        ArbitrageKind kind, string symbol, OpportunityLeg income, OpportunityLeg? pay, decimal notional = 6_000m) => new()
        {
            Kind = kind,
            Symbol = symbol,
            Structure = pay is null ? $"现货 + 空 {income.Venue}" : $"空 {income.Venue} / 多 {pay.Venue}",
            Summary = "测试机会",
            Sources = [],
            IncomeLeg = income,
            PayLeg = pay,
            Analysis = new CostAnalysis(notional, 100m, 30m, [], [], [], 12.5m, 5m, null, notional)
        };

    private static ArbitrageOpportunity BtcSpreadBinanceOkx() => Opportunity(
        ArbitrageKind.FundingSpread, "BTC", new OpportunityLeg("Binance", "BTCUSDT"), new OpportunityLeg("OKX", "BTC-USDT-SWAP"));

    [TestMethod]
    public void Assess_WhenBothVenuesAreConfiguredLive_ShouldPlanTheShortOnTheIncomeVenueAndTheLongOnThePayVenue()
    {
        var opportunity = BtcSpreadBinanceOkx();

        var assessment = CreatePlanner(BinanceFutures, OkxFutures).Assess(opportunity);

        Assert.IsTrue(assessment.CanHedge);
        Assert.IsNull(assessment.ObserveOnlyReason);
        var option = assessment.Live!;
        Assert.IsFalse(option.IsTestnet);
        Assert.AreEqual(HedgeKind.FundingSpread, option.Plan.Kind);
        Assert.AreEqual("BTC", option.Plan.BaseAsset);
        Assert.AreEqual(new HedgeLegPlan(BinanceFutures, "BTCUSDT"), option.Plan.ShortLeg, "收取资金费的一侧做空");
        Assert.AreEqual(new HedgeLegPlan(OkxFutures, "BTCUSDT"), option.Plan.LongLeg, "支付侧做多；各场所的合约名由客户端换算，计划里用统一的内部交易对");
        Assert.AreEqual(6_000m, option.Plan.NotionalUsd);
        Assert.AreEqual(opportunity.Key, option.Plan.RadarRecordKey);
        Assert.AreEqual(12.5m, option.Plan.RadarNetAnnualizedPercent);
        Assert.IsNull(assessment.Testnet);
    }

    [TestMethod]
    public void Assess_WhenLiveAndTestEnvironmentsAreBothConfigured_ShouldOfferBothWithoutMixingThem()
    {
        var assessment = CreatePlanner(BinanceFutures, OkxFutures, BinanceFuturesTestnet, OkxFuturesTestnet)
            .Assess(BtcSpreadBinanceOkx());

        Assert.HasCount(2, assessment.Options);
        Assert.IsFalse(assessment.Options[0].IsTestnet);
        Assert.IsTrue(assessment.Options[1].IsTestnet);
        Assert.AreEqual(BinanceFuturesTestnet, assessment.Testnet!.Plan.ShortLeg.Environment);
        Assert.AreEqual(OkxFuturesTestnet, assessment.Testnet.Plan.LongLeg.Environment);
        StringAssert.Contains(assessment.Testnet.Description, "OKX 模拟合约（做多）");
    }

    [TestMethod]
    public void Assess_WhenOneLegIsLiveAndTheOtherOnlyHasATestEnvironment_ShouldObserveOnlyAndNameWhatIsMissing()
    {
        var assessment = CreatePlanner(BinanceFutures, OkxFuturesTestnet).Assess(BtcSpreadBinanceOkx());

        Assert.IsFalse(assessment.CanHedge, "测试环境的仓位对冲不了实盘风险，不能混搭");
        StringAssert.Contains(assessment.ObserveOnlyReason!, "实盘缺 OKX 实盘合约");
        StringAssert.Contains(assessment.ObserveOnlyReason!, "测试环境缺 Binance Futures Testnet");
    }

    [TestMethod]
    public void Assess_WhenAVenueIsNotConfigured_ShouldObserveOnly()
    {
        var opportunity = Opportunity(
            ArbitrageKind.FundingSpread, "ETH", new OpportunityLeg("Hyperliquid", "ETH"), new OpportunityLeg("Binance", "ETHUSDT"));

        var assessment = CreatePlanner(BinanceFutures, OkxFutures).Assess(opportunity);

        Assert.IsFalse(assessment.CanHedge);
        StringAssert.Contains(assessment.ObserveOnlyReason!, "Hyperliquid 实盘永续");
    }

    [TestMethod]
    public void Assess_ForAThousandMultipleContract_ShouldObserveOnlyBecauseUnitsDifferAcrossVenues()
    {
        var opportunity = Opportunity(
            ArbitrageKind.FundingSpread, "PEPE", new OpportunityLeg("Hyperliquid", "kPEPE"), new OpportunityLeg("Binance", "1000PEPEUSDT"));

        var assessment = CreatePlanner(BinanceFutures, HyperliquidFutures).Assess(opportunity);

        Assert.IsFalse(assessment.CanHedge, "两个场所都配置了，也不能对冲单位不同的千倍合约");
        StringAssert.Contains(assessment.ObserveOnlyReason!, "千倍合约");
        StringAssert.Contains(assessment.ObserveOnlyReason!, "kPEPE");
    }

    [TestMethod]
    public void Assess_ForSpotPerpCarry_ShouldBuyBinanceSpotAndShortThePerpVenue()
    {
        var opportunity = Opportunity(ArbitrageKind.SpotPerpCarry, "BTC", new OpportunityLeg("Hyperliquid", "BTC"), null);

        var assessment = CreatePlanner(BinanceSpot, HyperliquidFutures, BinanceSpotDemo).Assess(opportunity);

        var option = assessment.Live!;
        Assert.AreEqual(HedgeKind.SpotPerpCarry, option.Plan.Kind);
        Assert.AreEqual(new HedgeLegPlan(BinanceSpot, "BTCUSDT"), option.Plan.LongLeg, "期现套利的多头腿固定是币安现货");
        Assert.AreEqual(new HedgeLegPlan(HyperliquidFutures, "BTCUSDT"), option.Plan.ShortLeg);
        Assert.IsNull(assessment.Testnet, "测试环境没有 Hyperliquid 测试网，凑不成测试组合");
    }

    [TestMethod]
    public void Assess_ForAnAlternativeRow_ShouldNotCarryTheRadarRecordKey()
    {
        var assessment = CreatePlanner(BinanceFutures, OkxFutures).Assess(BtcSpreadBinanceOkx(), isAlternative: true);

        Assert.IsNull(assessment.Live!.Plan.RadarRecordKey, "替代行没有雷达战绩记录，不能拿一个不存在的键去对照");
        Assert.AreEqual(12.5m, assessment.Live.Plan.RadarNetAnnualizedPercent, "展示给用户的预期年化仍随计划带上");
    }

    [TestMethod]
    public void Scope_ShouldFollowTheConfiguredEnvironmentsAndPreferLive()
    {
        var live = CreatePlanner(BinanceFutures, OkxFuturesTestnet, BinanceSpot, BinanceSpotDemo).Current;

        CollectionAssert.AreEquivalent(new[] { "Binance" }, live.PerpVenues.ToArray(), "有实盘环境时只按实盘算，不把测试环境的场所掺进来");
        Assert.IsTrue(live.SpotAvailable);

        var testOnly = CreatePlanner(BinanceFuturesTestnet, OkxFuturesTestnet, BinanceSpotDemo).Current;

        CollectionAssert.AreEquivalent(new[] { "Binance", "OKX" }, testOnly.PerpVenues.ToArray(), "只配置了测试环境（验证阶段）时按测试环境算");
        Assert.IsTrue(testOnly.SpotAvailable);

        var none = CreatePlanner().Current;

        Assert.IsTrue(none.IsEmpty);
    }

    [TestMethod]
    public void Scope_WithALiveSpotButOnlyTestnetFutures_ShouldFallBackToTheTestEnvironment()
    {
        // 多配了一个实盘现货不该让合约范围落空：没有任何实盘合约环境，验证阶段仍按测试环境算
        var scope = CreatePlanner(BinanceSpot, BinanceFuturesTestnet, OkxFuturesTestnet, BinanceSpotDemo).Current;

        CollectionAssert.AreEquivalent(new[] { "Binance", "OKX" }, scope.PerpVenues.ToArray());
        Assert.IsTrue(scope.SpotAvailable, "测试环境按测试现货（Demo）判断，不借用实盘现货");
        Assert.IsFalse(scope.IsEmpty);
    }

    [TestMethod]
    public void Scope_WithOnlyALiveSpot_ShouldBeEmptyBecauseThereIsNoPerpLegToHedgeWith()
    {
        Assert.IsTrue(CreatePlanner(BinanceSpot).Current.IsEmpty);
    }

    [TestMethod]
    public void Scope_ShouldRejectNonCanonicalContractsAndUnconfiguredVenues()
    {
        var scope = CreatePlanner(BinanceFutures, OkxFutures).Current;

        Assert.IsTrue(scope.Allows("BTC", new MarketAssistant.Agents.Tools.Models.Crypto.VenueDerivativesQuote { Venue = "OKX", Contract = "BTC-USDT-SWAP" }));
        Assert.IsFalse(scope.Allows("PEPE", new MarketAssistant.Agents.Tools.Models.Crypto.VenueDerivativesQuote { Venue = "Binance", Contract = "1000PEPEUSDT" }));
        Assert.IsFalse(scope.Allows("BTC", new MarketAssistant.Agents.Tools.Models.Crypto.VenueDerivativesQuote { Venue = "Hyperliquid", Contract = "BTC" }));
        Assert.IsFalse(scope.Allows("BTC", new MarketAssistant.Agents.Tools.Models.Crypto.VenueDerivativesQuote { Venue = "OKX", Contract = null }));
    }
}
