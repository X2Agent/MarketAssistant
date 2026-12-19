namespace MarketAssistant.Applications.AssetScreener.Models;

public sealed record AssetScreenerResult(
    List<ScreenerAssetInfo> Assets,
    string Source,
    int? ExcludedCount,
    int? OverLimitCount,
    string? DataLimitation = null);
