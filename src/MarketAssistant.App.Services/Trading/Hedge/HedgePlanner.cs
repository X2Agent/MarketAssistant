using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>一个可开的对冲方案：两条腿落在哪两个已配置的环境（同为实盘，或同为测试环境）。</summary>
public sealed record HedgeOption(HedgePlan Plan, bool IsTestnet)
{
    /// <summary>按钮提示：两条腿各自的环境与方向。</summary>
    public string Description =>
        $"{TradingEnvironmentService.GetDisplayName(Plan.LongLeg.Environment)}（做多）" +
        $" ↔ {TradingEnvironmentService.GetDisplayName(Plan.ShortLeg.Environment)}（做空）";
}

/// <summary>
/// 雷达机会的可执行性：有可开的方案就出「对冲」按钮；一个都没有时只观察，并写明原因。
/// </summary>
public sealed record HedgeAssessment(IReadOnlyList<HedgeOption> Options, string? ObserveOnlyReason)
{
    public bool CanHedge => Options.Count > 0;

    public HedgeOption? Live => Options.FirstOrDefault(option => !option.IsTestnet);

    public HedgeOption? Testnet => Options.FirstOrDefault(option => option.IsTestnet);
}

/// <summary>
/// 把雷达机会翻译成对冲计划（纯计算，不访问交易所）：判定两条腿能不能落在已配置的环境里，并给出可执行范围。
/// 新增场所不改本类：场所只要在 <see cref="DerivativesVenues.Of"/> 登记并有已配置的环境即可。
/// </summary>
public sealed class HedgePlanner(TradingRuntimes runtimes) : IHedgeScopeProvider
{
    /// <summary>期现套利的现货腿固定在币安：雷达的现货价就取自币安现货。</summary>
    private const TradingVenue SpotVenue = TradingVenue.Binance;

    /// <summary>
    /// 当前的可执行范围。实盘优先；只配置了测试环境（验证阶段）时，替代方案按测试环境算。
    /// </summary>
    public HedgeScope Current
    {
        get
        {
            var configured = runtimes.ConfiguredEnvironments;
            // 有实盘合约环境就按实盘算；没有（只有测试环境，或只配了实盘现货）才按测试环境算——
            // 判据不能是「全部环境都是测试」：只多配一个实盘现货就会让合约范围落空
            var testnet = !configured.Any(environment => environment.IsFutures && !environment.IsTestnet);
            return new HedgeScope(
                configured
                    .Where(environment => environment.IsFutures && environment.IsTestnet == testnet)
                    .Select(environment => DerivativesVenues.Of(environment.Venue))
                    .ToHashSet(StringComparer.Ordinal),
                configured.Any(environment =>
                    environment.Venue == SpotVenue && !environment.IsFutures && environment.IsTestnet == testnet));
        }
    }

    /// <param name="opportunity">资金费类机会（跨所费率差或期现套利），调用方保证 <see cref="ArbitrageOpportunity.IsFunding"/></param>
    /// <param name="isAlternative">是否为「可执行替代」行：它没有对应的雷达战绩记录，计划里不带机会键</param>
    public HedgeAssessment Assess(ArbitrageOpportunity opportunity, bool isAlternative = false)
    {
        var shortLeg = opportunity.IncomeLeg!;
        var longLeg = opportunity.PayLeg;
        var symbol = opportunity.Symbol;

        foreach (var leg in new[] { shortLeg, longLeg }.OfType<OpportunityLeg>())
        {
            if (!HedgeScope.IsCanonicalContract(symbol, leg.Venue, leg.Contract))
            {
                return Observe(
                    $"{leg.Venue} 的合约 {leg.Contract} 不是常规的 {symbol} 永续合约（千倍合约，各场所合约单位不同），应用不做单位换算，只能观察");
            }
        }

        var shortVenue = TradingVenueOf(shortLeg.Venue);
        var longVenue = longLeg is null ? SpotVenue : TradingVenueOf(longLeg.Venue);
        if (shortVenue is null || longVenue is null)
            return Observe($"雷达场所 {(shortVenue is null ? shortLeg.Venue : longLeg!.Venue)} 还没有对应的交易场所实现，只能观察");

        var configured = runtimes.ConfiguredEnvironments;
        var kind = opportunity.Kind == ArbitrageKind.SpotPerpCarry ? HedgeKind.SpotPerpCarry : HedgeKind.FundingSpread;
        var options = new List<HedgeOption>();
        var missingByMode = new Dictionary<bool, List<string>>();
        foreach (var testnet in new[] { false, true })
        {
            var shortEnvironment = EnvironmentOf(shortVenue.Value, futures: true, testnet);
            var longEnvironment = EnvironmentOf(longVenue.Value, futures: longLeg is not null, testnet);
            var missing = new[] { shortEnvironment, longEnvironment }
                .Where(environment => !configured.Contains(environment))
                .Select(TradingEnvironmentService.GetDisplayName)
                .ToList();
            if (missing.Count > 0)
            {
                missingByMode[testnet] = missing;
                continue;
            }

            options.Add(new HedgeOption(
                new HedgePlan(
                    kind,
                    symbol,
                    new HedgeLegPlan(longEnvironment, symbol + "USDT"),
                    new HedgeLegPlan(shortEnvironment, symbol + "USDT"),
                    opportunity.Analysis.NotionalUsd,
                    isAlternative ? null : opportunity.Key,
                    opportunity.Analysis.NetAnnualizedPercent),
                testnet));
        }

        return options.Count > 0
            ? new HedgeAssessment(options, null)
            : Observe(
                $"没有同为实盘或同为测试环境的已配置环境：实盘缺 {string.Join("、", missingByMode[false])}；" +
                $"测试环境缺 {string.Join("、", missingByMode[true])}");
    }

    private static HedgeAssessment Observe(string reason) => new([], reason);

    private static TradingVenue? TradingVenueOf(string derivativesVenue) =>
        Enum.GetValues<TradingVenue>().Cast<TradingVenue?>()
            .FirstOrDefault(venue => DerivativesVenues.Of(venue!.Value) == derivativesVenue);

    private static TradingEnvironment EnvironmentOf(TradingVenue venue, bool futures, bool testnet) =>
        new(venue, (futures, testnet) switch
        {
            (true, false) => TradingMode.LiveFutures,
            (true, true) => TradingMode.FuturesTestnet,
            (false, false) => TradingMode.LiveSpot,
            (false, true) => TradingMode.SpotDemo
        });
}
