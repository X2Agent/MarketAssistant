using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// DexScreener 客户端：多链 DEX 行情（热门代币搜索、交易对流动性/涨跌幅）。
/// 免费公开接口，无需 API Key；文档 https://docs.dexscreener.com/api/reference。
/// </summary>
public sealed class DexScreenerClient(IHttpClientFactory httpClientFactory, ILogger<DexScreenerClient> logger)
{
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<DexScreenerClient> _logger = logger;

    /// <summary>
    /// 按关键字搜索 DEX 交易对（代币符号/名称/合约地址均可）。
    /// </summary>
    /// <param name="query">搜索关键字，如 "PEPE" 或合约地址</param>
    public async Task<List<DexScreenerPair>> SearchPairsAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new FriendlyException("DexScreener 搜索关键字不能为空");

        var url = $"latest/dex/search?q={Uri.EscapeDataString(query.Trim())}";
        _logger.LogDebug("调用 DexScreener 搜索: {Query}", query);

        var response = await GetJsonAsync<DexScreenerSearchResponse>(
            url, $"搜索链上交易对失败: {query}，请检查网络连接", cancellationToken);
        return response?.Pairs ?? [];
    }

    /// <summary>
    /// 获取指定代币合约在指定链上的所有 DEX 交易对。链 ID 经 ChainRegistry 归一化为链全名。
    /// </summary>
    /// <param name="chainId">链 ID，支持规范名（ethereum/bsc/solana 等）及数字、别名等常见写法</param>
    /// <param name="tokenAddress">代币合约地址</param>
    public async Task<List<DexScreenerPair>> GetTokenPairsAsync(string chainId, string tokenAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tokenAddress))
            throw new FriendlyException("获取链上交易对需要指定代币合约地址");

        var canonicalChain = ChainRegistry.Normalize(chainId);
        var url = $"token-pairs/v1/{Uri.EscapeDataString(canonicalChain)}/{tokenAddress.Trim()}";
        _logger.LogDebug("调用 DexScreener 交易对查询: {ChainId} {TokenAddress}", chainId, tokenAddress);

        var pairs = await GetJsonAsync<List<DexScreenerPair>>(
            url, "获取链上交易对失败，请检查链 ID 与合约地址是否正确", cancellationToken);
        return pairs ?? [];
    }

    /// <summary>
    /// 按交易对地址批量取同一条链上的最新行情。地址个数由调用方控制在 30 以内（超出时接口静默返回空）；
    /// 未知地址被接口忽略，空结果表示“没有数据”而不是失败。
    /// </summary>
    public async Task<List<DexScreenerPair>> GetPairsAsync(string chainId, IReadOnlyCollection<string> pairAddresses, CancellationToken cancellationToken = default)
    {
        var canonicalChain = ChainRegistry.Normalize(chainId);
        var url = $"latest/dex/pairs/{Uri.EscapeDataString(canonicalChain)}/{string.Join(',', pairAddresses)}";
        _logger.LogDebug("调用 DexScreener 批量交易对行情: {ChainId} {Count} 个", chainId, pairAddresses.Count);

        var response = await GetJsonAsync<DexScreenerSearchResponse>(
            url, "获取链上交易对行情失败，请检查网络连接", cancellationToken);
        return response?.Pairs ?? [];
    }

    private async Task<T?> GetJsonAsync<T>(string url, string networkFailureMessage, CancellationToken cancellationToken)
    {
        try
        {
            using var httpClient = _httpClientFactory.CreateClient("DexScreener");
            return await httpClient.GetFromJsonAsync<T>(url, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            _logger.LogError(ex, "DexScreener API TLS 连接被重置: {Url}", url);
            throw new FriendlyException(
                "链上行情接口 TLS 连接被重置，多为当前网络对该域名的干扰：请在代理软件的分流规则中将 api.dexscreener.com 设为走代理线路后重试", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "调用 DexScreener 失败: {Url}", url);
            throw new FriendlyException(networkFailureMessage, ex);
        }
        catch (Exception ex) when (ex is not (FriendlyException or OperationCanceledException))
        {
            _logger.LogError(ex, "解析 DexScreener 数据失败: {Url}", url);
            throw new FriendlyException($"解析链上交易对数据失败: {ex.Message}", ex);
        }
    }
}
