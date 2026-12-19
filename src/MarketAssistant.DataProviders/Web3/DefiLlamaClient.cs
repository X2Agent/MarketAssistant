using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// DefiLlama 免 Key 数据客户端：协议 TVL 目录、链 TVL、协议/链的手续费与 DEX 成交量、稳定币供应与价格。
/// 仅负责 HTTP 访问、解析与短时缓存；故障向外抛出，由上层按工具隔离。字段口径见本层 AGENTS.md。
/// </summary>
public sealed class DefiLlamaClient(IHttpClientFactory httpClientFactory, IMemoryCache memoryCache)
{
    private const string ClientName = "DefiLlama";
    private const string StablecoinsUrl = "https://stablecoins.llama.fi/stablecoins?includePrices=true";

    // 不去掉图表序列时单个协议响应可达 1.5 MB，而这里只读汇总数字
    private const string ExcludeCharts = "excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true";

    private static readonly TimeSpan DirectoryCacheDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SummaryCacheDuration = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 协议目录（约 9 千条、响应约 10 MB），缓存后供名称/符号解析与 TVL 读取。
    /// </summary>
    public async Task<List<DefiLlamaProtocol>> GetProtocolsAsync(CancellationToken cancellationToken = default) =>
        (await FetchAsync<List<DefiLlamaProtocol>>("protocols", DirectoryCacheDuration, missingAsNull: false, cancellationToken))!;

    public async Task<List<DefiLlamaChain>> GetChainsAsync(CancellationToken cancellationToken = default) =>
        (await FetchAsync<List<DefiLlamaChain>>("v2/chains", DirectoryCacheDuration, missingAsNull: false, cancellationToken))!;

    /// <summary>
    /// 协议级汇总（手续费 / 协议收入 / DEX 成交量）。slug 须取自 <see cref="GetProtocolsAsync"/>，
    /// 父协议用去掉 "parent#" 的 slug 即可得到各版本合计；DefiLlama 没有该口径数据时返回 null。
    /// </summary>
    public Task<DefiLlamaSummary?> GetProtocolSummaryAsync(DefiLlamaMetric metric, string slug, CancellationToken cancellationToken = default) =>
        FetchAsync<DefiLlamaSummary>(BuildDimensionPath("summary", metric, slug), SummaryCacheDuration, missingAsNull: true, cancellationToken);

    /// <summary>
    /// 链级汇总。chainName 须取自 <see cref="GetChainsAsync"/>（未收录的链名 DefiLlama 返回 500）；没有该口径数据时返回 null。
    /// </summary>
    public Task<DefiLlamaSummary?> GetChainSummaryAsync(DefiLlamaMetric metric, string chainName, CancellationToken cancellationToken = default) =>
        FetchAsync<DefiLlamaSummary>(BuildDimensionPath("overview", metric, chainName), SummaryCacheDuration, missingAsNull: true, cancellationToken);

    /// <summary>全部稳定币（含价格与流通量快照，响应约 0.6 MB）。</summary>
    public async Task<List<DefiLlamaStablecoin>> GetStablecoinsAsync(CancellationToken cancellationToken = default) =>
        (await FetchAsync<DefiLlamaStablecoinResponse>(StablecoinsUrl, SummaryCacheDuration, missingAsNull: false, cancellationToken))!.PeggedAssets;

    private static string BuildDimensionPath(string scope, DefiLlamaMetric metric, string target)
    {
        var escapedTarget = Uri.EscapeDataString(target);
        return metric switch
        {
            DefiLlamaMetric.Fees => $"{scope}/fees/{escapedTarget}?{ExcludeCharts}",
            DefiLlamaMetric.Revenue => $"{scope}/fees/{escapedTarget}?dataType=dailyRevenue&{ExcludeCharts}",
            DefiLlamaMetric.DexVolume => $"{scope}/dexs/{escapedTarget}?{ExcludeCharts}",
            _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null)
        };
    }

    /// <summary>
    /// 带缓存的 GET。missingAsNull 为 true 时 400/404 表示 DefiLlama 没有该对象的数据，
    /// 返回 null 并一并缓存；其余非 2xx（含 5xx）一律抛出，不缓存。
    /// </summary>
    private Task<T?> FetchAsync<T>(string url, TimeSpan cacheDuration, bool missingAsNull, CancellationToken cancellationToken)
        where T : class =>
        memoryCache.GetOrCreateAsync($"DefiLlama:{url}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = cacheDuration;

            using var httpClient = httpClientFactory.CreateClient(ClientName);
            using var response = await httpClient.GetAsync(url, cancellationToken);
            if (missingAsNull && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                return null;

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        });
}
