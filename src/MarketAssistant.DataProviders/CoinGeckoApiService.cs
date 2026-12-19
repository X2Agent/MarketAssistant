using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders;

/// <summary>
/// CoinGecko API服务（含客户端限流，免费版 30 次/分钟）
/// </summary>
public sealed class CoinGeckoApiService(
    IHttpClientFactory httpClientFactory,
    ILogger<CoinGeckoApiService> logger,
    IMemoryCache? memoryCache = null)
{
    private const string CoinsListSymbolMapCacheKey = "CoinGecko:CoinsListSymbolMap";
    private static readonly TimeSpan CoinsListCacheDuration = TimeSpan.FromHours(12);

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<CoinGeckoApiService> _logger = logger;
    private readonly IMemoryCache? _memoryCache = memoryCache;
    private Dictionary<string, string>? _fallbackSymbolMap;
    private DateTimeOffset _fallbackSymbolMapExpiresAt;

    // 统一限流：令牌桶容量 1、每 2.5 秒补充 1 个令牌，等价于串行 + 最小 2.5s 请求间隔。
    // QueueLimit 有限：突发排队超过 8 个直接失败并抛错（无界排队会让调用方长时间悬挂）
    private static readonly TokenBucketRateLimiter Throttle = new(new TokenBucketRateLimiterOptions
    {
        TokenLimit = 1,
        TokensPerPeriod = 1,
        ReplenishmentPeriod = TimeSpan.FromMilliseconds(2500),
        QueueLimit = 8,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        AutoReplenishment = true
    });

    // 支持 API 返回的字符串数值/null 自动容错转换为 decimal?（CoinGeckoMarket 全为 decimal?）
    private static readonly JsonSerializerOptions CoinGeckoJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new StringToDecimalConverter() }
    };

    /// <summary>
    /// 限流执行：确保请求间隔不低于 MinRequestIntervalMs（约 24 次/分钟）
    /// </summary>
    private async Task<T> ThrottledExecuteAsync<T>(Func<HttpClient, Task<T>> action, CancellationToken cancellationToken)
    {
        // AcquireAsync 在令牌不足时按 QueueLimit 排队等待，天然实现串行 + 固定间隔
        using RateLimitLease lease = await Throttle.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired)
            throw new InvalidOperationException("CoinGecko 限流租约获取失败");

        using var httpClient = _httpClientFactory.CreateClient("CoinGecko");
        return await action(httpClient);
    }

    public async Task<List<CoinGeckoMarket>> GetCoinsMarketsAsync(
        string vsCurrency = "usd",
        string? category = null,
        string? order = "market_cap_desc",
        int perPage = 100,
        int page = 1,
        string? priceChangePercentage = null,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>
        {
            $"vs_currency={vsCurrency}",
            $"order={order}",
            $"per_page={perPage}",
            $"page={page}",
            "sparkline=false"
        };

        if (!string.IsNullOrWhiteSpace(category))
            queryParams.Add($"category={category}");
        if (!string.IsNullOrWhiteSpace(priceChangePercentage))
            queryParams.Add($"price_change_percentage={priceChangePercentage}");

        var url = $"coins/markets?{string.Join("&", queryParams)}";
        _logger.LogDebug("调用CoinGecko API: {Url}", url);

        return await ThrottledExecuteAsync(async httpClient =>
        {
            var response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();

            var markets = await response.Content.ReadFromJsonAsync<List<CoinGeckoMarket>>(
                CoinGeckoJsonOptions,
                cancellationToken);

            _logger.LogInformation("成功获取CoinGecko市场数据，币种数量: {Count}", markets?.Count ?? 0);
            return markets ?? [];
        }, cancellationToken);
    }

    public async Task<JsonArray?> GetCoinMarketDataAsync(
        string coinId,
        string vsCurrency = "usd",
        string priceChangePercentage = "24h,7d,30d",
        CancellationToken cancellationToken = default)
    {
        var url = $"coins/markets?vs_currency={vsCurrency}&ids={coinId}&order=market_cap_desc&sparkline=false&price_change_percentage={priceChangePercentage}";
        _logger.LogDebug("调用CoinGecko单币种API: {CoinId}", coinId);

        return await ThrottledExecuteAsync(async httpClient =>
            await httpClient.GetFromJsonAsync<JsonArray>(url, cancellationToken),
            cancellationToken);
    }

    public async Task<CoinGeckoTickersResponse?> GetCoinTickersAsync(
        string coinId,
        CancellationToken cancellationToken = default)
    {
        var url = $"coins/{coinId}/tickers?include_exchange_logo=false";
        _logger.LogDebug("调用CoinGecko Tickers API: {CoinId}", coinId);

        return await ThrottledExecuteAsync(async httpClient =>
            await httpClient.GetFromJsonAsync<CoinGeckoTickersResponse>(
                url,
                CoinGeckoJsonOptions,
                cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// 获取全网宏观指标（<c>GET /global</c>）：总市值(USD)、24h 市值涨跌幅、BTC 主导率。
    /// 一次请求即得顶栏行情条所需的 Crypto 市场级指标。失败/无数据返回 null（上层降级）。
    /// </summary>
    public async Task<(decimal TotalMarketCapUsd, decimal MarketCapChangePct24h, decimal BtcDominancePct)?>
        GetGlobalStatsAsync(CancellationToken cancellationToken = default)
    {
        var json = await ThrottledExecuteAsync(async httpClient =>
            await httpClient.GetStringAsync("global", cancellationToken),
            cancellationToken);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data))
            return null;

        decimal totalCap = 0, capChange = 0, btcDominance = 0;

        if (data.TryGetProperty("total_market_cap", out var tmc)
            && tmc.TryGetProperty("usd", out var tmcUsd))
            decimal.TryParse(tmcUsd.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out totalCap);

        if (data.TryGetProperty("market_cap_change_percentage_24h_usd", out var mcc))
            decimal.TryParse(mcc.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out capChange);

        if (data.TryGetProperty("market_cap_percentage", out var mcp)
            && mcp.TryGetProperty("btc", out var btc))
            decimal.TryParse(btc.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out btcDominance);

        if (totalCap == 0 && btcDominance == 0)
            return null;

        return (totalCap, capChange, btcDominance);
    }

    public async Task<CoinGeckoSearchResponse?> SearchCoinsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var url = $"search?query={Uri.EscapeDataString(query)}";
        _logger.LogDebug("调用CoinGecko Search API: {Query}", query);

        return await ThrottledExecuteAsync(async httpClient =>
        {
            var response = await httpClient.GetFromJsonAsync<CoinGeckoSearchResponse>(
                url,
                CoinGeckoJsonOptions,
                cancellationToken);

            _logger.LogInformation("CoinGecko搜索结果: {Count}个币种", response?.Coins?.Count ?? 0);
            return response;
        }, cancellationToken);
    }

    /// <summary>
    /// 根据币种符号获取完整项目数据（含描述、分类、市场数据、社区数据、开发者数据）
    /// 内部通过 /coins/list 建立 symbol→id 映射，再调用 /coins/{id} 获取详情
    /// </summary>
    public async Task<CoinGeckoCoinDetail?> GetCoinBySymbolAsync(
        string symbol,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("币种符号不能为空", nameof(symbol));

        // 提取基础币种（BTCUSDT → BTC）
        var baseSymbol = MarketAssistant.Infrastructure.Core.CryptoSymbolConverter.ExtractBaseCurrency(symbol);
        if (string.IsNullOrEmpty(baseSymbol))
            baseSymbol = symbol.ToUpperInvariant();

        var coinId = await ResolveCoinIdAsync(baseSymbol, cancellationToken);
        if (string.IsNullOrEmpty(coinId))
        {
            _logger.LogWarning("无法解析 CoinGecko coinId: {Symbol}", baseSymbol);
            return null;
        }

        var url = $"coins/{coinId}?localization=true&tickers=false&market_data=true&community_data=true&developer_data=true&sparkline=false";
        _logger.LogDebug("调用CoinGecko /coins/{{id}}: {CoinId}", coinId);

        return await ThrottledExecuteAsync(async httpClient =>
        {
            var response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            var detail = await response.Content.ReadFromJsonAsync<CoinGeckoCoinDetail>(
                CoinGeckoJsonOptions, cancellationToken);
            _logger.LogInformation("成功获取CoinGecko项目详情: {Name} ({Id})", detail?.Name, coinId);
            return detail;
        }, cancellationToken);
    }

    /// <summary>
    /// 按链与合约地址获取完整项目数据（<c>/coins/{platform}/contract/{address}</c>，字段同 <c>/coins/{id}</c>）。
    /// CoinGecko 没有收录该合约（HTTP 404）返回 null；其余失败向外抛出。
    /// </summary>
    /// <param name="platformId">CoinGecko 资产平台 ID，见 <c>ChainRegistry.ToCoinGeckoPlatformId</c></param>
    public async Task<CoinGeckoCoinDetail?> GetCoinByContractAsync(
        string platformId,
        string contractAddress,
        CancellationToken cancellationToken = default)
    {
        var url = $"coins/{Uri.EscapeDataString(platformId)}/contract/{Uri.EscapeDataString(contractAddress)}";
        _logger.LogDebug("调用CoinGecko /coins/{{platform}}/contract: {Platform} {Contract}", platformId, contractAddress);

        return await ThrottledExecuteAsync(async httpClient =>
        {
            var response = await httpClient.GetAsync(url, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<CoinGeckoCoinDetail>(CoinGeckoJsonOptions, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// 解析 symbol → coinId（先查内置映射表，未命中则调用 /coins/list）
    /// </summary>
    private async Task<string?> ResolveCoinIdAsync(string baseSymbol, CancellationToken cancellationToken)
    {
        // 优先使用内置映射表（覆盖主流币种，避免一次 HTTP 请求）。
        // TryGet 区分"未命中"与"映射值恰与输入相同"（如 dai→dai），后者不再白打一次 /coins/list
        if (MarketAssistant.Infrastructure.Core.CryptoSymbolConverter.TryGetCoinGeckoId(baseSymbol, out var mappedId))
        {
            return mappedId;
        }

        // 未命中映射表，调用 /coins/list 查询并缓存全量 symbol → id 映射字典，避免长尾币种重复下载数 MB 列表
        try
        {
            var symbolMap = await GetOrLoadCoinsListSymbolMapAsync(cancellationToken);
            return symbolMap != null && symbolMap.TryGetValue(baseSymbol, out var resolvedId)
                ? resolvedId
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "调用 /coins/list 解析 coinId 失败: {Symbol}", baseSymbol);
            return null;
        }
    }

    private async Task<Dictionary<string, string>?> GetOrLoadCoinsListSymbolMapAsync(CancellationToken cancellationToken)
    {
        if (_memoryCache != null &&
            _memoryCache.TryGetValue<Dictionary<string, string>>(CoinsListSymbolMapCacheKey, out var cachedMap) &&
            cachedMap != null)
        {
            return cachedMap;
        }

        if (_fallbackSymbolMap != null && DateTimeOffset.UtcNow < _fallbackSymbolMapExpiresAt)
        {
            return _fallbackSymbolMap;
        }

        return await ThrottledExecuteAsync(async httpClient =>
        {
            var response = await httpClient.GetAsync("coins/list", cancellationToken);
            response.EnsureSuccessStatusCode();

            var coins = await response.Content.ReadFromJsonAsync<List<CoinGeckoCoinListItem>>(
                CoinGeckoJsonOptions, cancellationToken);

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (coins != null)
            {
                foreach (var coin in coins)
                {
                    if (!string.IsNullOrWhiteSpace(coin.Symbol) && !string.IsNullOrWhiteSpace(coin.Id))
                    {
                        map.TryAdd(coin.Symbol, coin.Id);
                    }
                }
            }

            _memoryCache?.Set(CoinsListSymbolMapCacheKey, map, CoinsListCacheDuration);
            _fallbackSymbolMap = map;
            _fallbackSymbolMapExpiresAt = DateTimeOffset.UtcNow.Add(CoinsListCacheDuration);
            return map;
        }, cancellationToken);
    }
}

/// <summary>
/// CoinGecko /coins/{id} 端点返回的完整币种详情
/// </summary>
public class CoinGeckoCoinDetail
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> Categories { get; set; } = [];
    public CoinGeckoCoinDescription? Description { get; set; }
    [JsonPropertyName("links")]
    public CoinGeckoCoinLinks? Links { get; set; }
    [JsonPropertyName("market_data")]
    public CoinGeckoCoinMarketData? MarketData { get; set; }
    [JsonPropertyName("community_data")]
    public CoinGeckoCoinCommunityData? CommunityData { get; set; }
    [JsonPropertyName("developer_data")]
    public CoinGeckoCoinDeveloperData? DeveloperData { get; set; }
    [JsonPropertyName("detail_platforms")]
    public Dictionary<string, JsonElement?>? DetailPlatforms { get; set; }
    [JsonPropertyName("market_cap_rank")]
    public int? MarketCapRank { get; set; }
    [JsonPropertyName("coingecko_rank")]
    public int? CoingeckoRank { get; set; }
    [JsonPropertyName("coingecko_score")]
    public decimal? CoingeckoScore { get; set; }
    [JsonPropertyName("sentiment_votes_up_percentage")]
    public decimal? SentimentVotesUpPercentage { get; set; }
    [JsonPropertyName("sentiment_votes_down_percentage")]
    public decimal? SentimentVotesDownPercentage { get; set; }
}

public class CoinGeckoCoinDescription
{
    public string En { get; set; } = string.Empty;
}

public class CoinGeckoCoinLinks
{
    public List<string> Homepage { get; set; } = [];
    [JsonPropertyName("twitter_screen_name")]
    public string TwitterScreenName { get; set; } = string.Empty;
    [JsonPropertyName("subreddit_url")]
    public string SubredditUrl { get; set; } = string.Empty;
    [JsonPropertyName("repos_url")]
    public CoinGeckoCoinReposUrl? ReposUrl { get; set; }
}

public class CoinGeckoCoinReposUrl
{
    public List<string> Github { get; set; } = [];
    public List<string> Bitbucket { get; set; } = [];
}

public class CoinGeckoCoinMarketData
{
    [JsonPropertyName("current_price")]
    public Dictionary<string, decimal?> CurrentPrice { get; set; } = [];
    [JsonPropertyName("market_cap")]
    public Dictionary<string, decimal?> MarketCap { get; set; } = [];
    [JsonPropertyName("total_volume")]
    public Dictionary<string, decimal?> TotalVolume { get; set; } = [];
    [JsonPropertyName("circulating_supply")]
    public decimal? CirculatingSupply { get; set; }
    [JsonPropertyName("total_supply")]
    public decimal? TotalSupply { get; set; }
    [JsonPropertyName("max_supply")]
    public decimal? MaxSupply { get; set; }
    [JsonPropertyName("price_change_percentage_24h_in_currency")]
    public Dictionary<string, decimal?> PriceChangePercentage24hInCurrency { get; set; } = [];
    [JsonPropertyName("price_change_percentage_7d_in_currency")]
    public Dictionary<string, decimal?> PriceChangePercentage7dInCurrency { get; set; } = [];
    [JsonPropertyName("price_change_percentage_30d_in_currency")]
    public Dictionary<string, decimal?> PriceChangePercentage30dInCurrency { get; set; } = [];
}

public class CoinGeckoCoinCommunityData
{
    [JsonPropertyName("twitter_followers")]
    public long? TwitterFollowers { get; set; }
    [JsonPropertyName("reddit_subscribers")]
    public long? RedditSubscribers { get; set; }
    [JsonPropertyName("reddit_average_posts_24h")]
    public decimal? RedditAveragePosts24h { get; set; }
    [JsonPropertyName("reddit_average_comments_24h")]
    public decimal? RedditAverageComments24h { get; set; }
    [JsonPropertyName("reddit_accounts_active_48h")]
    public decimal? RedditAccountsActive48h { get; set; }
}

public class CoinGeckoCoinDeveloperData
{
    public int? Forks { get; set; }
    public int? Stars { get; set; }
    public int? Subscribers { get; set; }
    [JsonPropertyName("total_issues")]
    public int? TotalIssues { get; set; }
    [JsonPropertyName("pull_requests_contributors")]
    public int? PullRequestsContributors { get; set; }
    [JsonPropertyName("commit_count_4_weeks")]
    public int? CommitCount4Weeks { get; set; }
}

public class CoinGeckoCoinListItem
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// CoinGecko市场数据模型
/// </summary>
public class CoinGeckoMarket
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;

    [JsonPropertyName("current_price")]
    public decimal? CurrentPrice { get; set; }

    [JsonPropertyName("market_cap")]
    public decimal? MarketCap { get; set; }

    [JsonPropertyName("market_cap_rank")]
    public int? MarketCapRank { get; set; }

    [JsonPropertyName("fully_diluted_valuation")]
    public decimal? FullyDilutedValuation { get; set; }

    [JsonPropertyName("total_volume")]
    public decimal? TotalVolume { get; set; }

    [JsonPropertyName("high_24h")]
    public decimal? High24h { get; set; }

    [JsonPropertyName("low_24h")]
    public decimal? Low24h { get; set; }

    [JsonPropertyName("price_change_24h")]
    public decimal? PriceChange24h { get; set; }

    [JsonPropertyName("price_change_percentage_24h")]
    public decimal? PriceChangePercentage24h { get; set; }

    [JsonPropertyName("market_cap_change_24h")]
    public decimal? MarketCapChange24h { get; set; }

    [JsonPropertyName("market_cap_change_percentage_24h")]
    public decimal? MarketCapChangePercentage24h { get; set; }

    [JsonPropertyName("circulating_supply")]
    public decimal? CirculatingSupply { get; set; }

    [JsonPropertyName("total_supply")]
    public decimal? TotalSupply { get; set; }

    [JsonPropertyName("max_supply")]
    public decimal? MaxSupply { get; set; }

    [JsonPropertyName("ath")]
    public decimal? Ath { get; set; }

    [JsonPropertyName("ath_change_percentage")]
    public decimal? AthChangePercentage { get; set; }

    [JsonPropertyName("ath_date")]
    public DateTime? AthDate { get; set; }

    [JsonPropertyName("atl")]
    public decimal? Atl { get; set; }

    [JsonPropertyName("atl_change_percentage")]
    public decimal? AtlChangePercentage { get; set; }

    [JsonPropertyName("atl_date")]
    public DateTime? AtlDate { get; set; }

    [JsonPropertyName("last_updated")]
    public DateTime? LastUpdated { get; set; }

    [JsonPropertyName("price_change_percentage_7d_in_currency")]
    public decimal? PriceChangePercentage7dInCurrency { get; set; }

    [JsonPropertyName("price_change_percentage_30d_in_currency")]
    public decimal? PriceChangePercentage30dInCurrency { get; set; }
}
