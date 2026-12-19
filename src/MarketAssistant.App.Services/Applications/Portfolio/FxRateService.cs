using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>
/// USD→CNY 汇率（open.er-api.com，免 Key，按日更新），成功结果缓存 6 小时。
/// 取不到时抛异常，调用方不得用过期或假定的汇率代替。
/// </summary>
public sealed class FxRateService(IHttpClientFactory httpClientFactory, IMemoryCache memoryCache)
{
    private const string CacheKey = "PortfolioFx:UsdCny";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    /// <exception cref="FriendlyException">网络失败或响应不完整</exception>
    public async Task<decimal> GetUsdToCnyAsync(CancellationToken cancellationToken = default) =>
        await memoryCache.GetOrCreateAsync(CacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheLifetime;
            return await FetchAsync(cancellationToken);
        });

    private async Task<decimal> FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var httpClient = httpClientFactory.CreateClient("ExchangeRate");
            var body = await httpClient.GetFromJsonAsync<ExchangeRateResponse>("v6/latest/USD", cancellationToken);
            return body is { Result: "success", Rates: { } rates } && rates.TryGetValue("CNY", out var rate) && rate > 0
                ? rate
                : throw new FriendlyException("汇率服务返回的数据不完整");
        }
        catch (HttpRequestException ex)
        {
            throw new FriendlyException("获取汇率失败，请检查网络连接", ex);
        }
    }

    private sealed record ExchangeRateResponse(string Result, Dictionary<string, decimal> Rates);
}
