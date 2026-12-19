using MarketAssistant.Services.Archive;

namespace MarketAssistant.ViewModels;

public sealed class OpinionNavigationParameter(ReportSummary report, MarketType market)
    : AssetNavigationParameter(report.AssetCode, null, marketType: market)
{
    public ReportSummary Report { get; } = report;
}
