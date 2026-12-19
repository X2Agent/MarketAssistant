using MarketAssistant.Agents.Tools.Models.Crypto;

namespace MarketAssistant.Applications.Market;

/// <summary>三个场所来源共用的报价组装：统一年化口径与展示精度。</summary>
internal static class VenueQuoteBuilder
{
    public const long MillisecondsPerHour = 3_600_000;

    private const decimal HoursPerYear = 8760m;

    /// <param name="fundingRate">一个结算周期的费率（小数，非百分比）。</param>
    /// <param name="intervalHours">结算周期（小时）；未知或不为正（由时间差推算时取整到 0）视为未知，此时年化也为 null，而不是除以 0。</param>
    public static VenueDerivativesQuote Build(
        string venue,
        string contract,
        decimal fundingRate,
        int? intervalHours,
        DateTimeOffset? nextFundingTime,
        decimal? markPrice,
        decimal? openInterestUsd)
    {
        var fundingRatePercent = fundingRate * 100;
        intervalHours = intervalHours is > 0 ? intervalHours : null;

        // 结果直接交给分析师与告警使用，按展示精度取整，避免十几位小数占用上下文
        return new VenueDerivativesQuote
        {
            Venue = venue,
            Status = VenueDataStatus.Available,
            Contract = contract,
            FundingRatePercent = Math.Round(fundingRatePercent, 6),
            FundingIntervalHours = intervalHours,
            NextFundingTime = nextFundingTime,
            AnnualizedFundingPercent = intervalHours is { } hours ? Math.Round(fundingRatePercent * HoursPerYear / hours, 2) : null,
            MarkPrice = markPrice,
            OpenInterestUsd = openInterestUsd is { } value ? Math.Round(value) : null
        };
    }
}
