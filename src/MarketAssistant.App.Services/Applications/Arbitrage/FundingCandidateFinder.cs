using MarketAssistant.Agents.Tools.Models.Crypto;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>资金费类机会的腿组合，成本分析之前的原料。</summary>
/// <param name="IncomeLeg">永续空头腿：收取资金费的一侧。</param>
/// <param name="PayLeg">跨所结构中的永续多头腿；期现结构为 null（多头腿是现货）。</param>
/// <param name="GrossAnnualizedPercent">毛年化（%，按单腿名义本金）。</param>
/// <param name="BasisPercent">期现结构里永续相对现货的基差（%）；跨所结构为 null。</param>
/// <param name="EntrySpreadBps">跨所结构的入场价差（bps）：(做空侧标记价 − 做多侧标记价) ÷ 做多侧标记价，正值有利；任一侧没有标记价或期现结构为 null。</param>
internal sealed record FundingCandidate(
    ArbitrageKind Kind,
    string Symbol,
    string Structure,
    string Summary,
    VenueDerivativesQuote IncomeLeg,
    VenueDerivativesQuote? PayLeg,
    decimal GrossAnnualizedPercent,
    decimal? BasisPercent,
    decimal? EntrySpreadBps = null)
{
    /// <summary>用到的永续合约中较小的持仓量，容量粗估取它。</summary>
    public decimal? SmallerOpenInterestUsd =>
        PayLeg is null
            ? IncomeLeg.OpenInterestUsd
            : IncomeLeg.OpenInterestUsd is { } income && PayLeg.OpenInterestUsd is { } pay ? Math.Min(income, pay) : null;

    public IReadOnlyList<string> Sources =>
        Kind == ArbitrageKind.SpotPerpCarry
            ? ["币安现货", IncomeLeg.Venue]
            : [IncomeLeg.Venue, PayLeg!.Venue];
}

/// <summary>
/// 从跨场所汇总里找出资金费类的腿组合（纯计算）。比较一律用年化值：各场所结算周期不同（8 / 4 / 1 小时），
/// 单期费率不能直接比，周期未知的场所不参与比较。
/// </summary>
internal static class FundingCandidateFinder
{
    /// <param name="derivatives">跨场所汇总。</param>
    /// <param name="spotPrice">币安现货价（USD）；没有现货交易对为 null。</param>
    public static IReadOnlyList<FundingCandidate> Find(CrossVenueDerivatives derivatives, decimal? spotPrice)
    {
        var ranked = derivatives.Venues
            .Where(venue => venue.AnnualizedFundingPercent is not null)
            .OrderBy(venue => venue.AnnualizedFundingPercent)
            .ToList();
        if (ranked.Count == 0)
            return [];

        var candidates = new List<FundingCandidate>();
        var highest = ranked[^1];
        var highestRate = highest.AnnualizedFundingPercent!.Value;

        if (ranked.Count >= 2)
        {
            var lowest = ranked[0];
            var lowestRate = lowest.AnnualizedFundingPercent!.Value;
            if (highestRate > lowestRate)
            {
                // 做空高价一侧、做多低价一侧：价差为正有利；两侧标记价缺一则不判断
                decimal? entrySpreadBps = highest.MarkPrice is > 0 && lowest.MarkPrice is > 0
                    ? (highest.MarkPrice.Value - lowest.MarkPrice.Value) / lowest.MarkPrice.Value * 10_000m
                    : null;
                var spreadText = entrySpreadBps is { } spread ? $"，入场价差 {spread:+0.#;-0.#;0} bps（做空侧标记价相对做多侧）" : string.Empty;
                candidates.Add(new FundingCandidate(
                    ArbitrageKind.FundingSpread,
                    derivatives.Symbol,
                    $"空 {highest.Venue} / 多 {lowest.Venue}",
                    $"做空 {highest.Venue} 永续（年化 {highestRate:+0.00;-0.00;0.00}%）+ 做多 {lowest.Venue} 永续（年化 {lowestRate:+0.00;-0.00;0.00}%），年化费率差 {highestRate - lowestRate:0.00}%{spreadText}",
                    highest,
                    lowest,
                    highestRate - lowestRate,
                    null,
                    entrySpreadBps));
            }
        }

        if (spotPrice is > 0 && highest.MarkPrice is { } markPrice && highestRate > 0)
        {
            var basisPercent = (markPrice - spotPrice.Value) / spotPrice.Value * 100m;
            candidates.Add(new FundingCandidate(
                ArbitrageKind.SpotPerpCarry,
                derivatives.Symbol,
                $"现货 + 空 {highest.Venue}",
                $"买入币安现货 + 做空 {highest.Venue} 永续（年化 {highestRate:+0.00;-0.00;0.00}%），永续相对现货基差 {basisPercent:+0.00;-0.00;0.00}%",
                highest,
                null,
                highestRate,
                basisPercent));
        }

        return candidates;
    }
}
