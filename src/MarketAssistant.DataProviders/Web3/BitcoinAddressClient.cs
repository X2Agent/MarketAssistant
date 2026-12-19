using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// BTC 地址余额客户端（blockstream.info 的 Esplora 接口，免 Key）。
/// 余额 = 已确认净额 + 内存池净额（含尚未确认的转入与转出）。
/// 查询公共接口会让服务商看到“IP—地址”的对应关系。
/// </summary>
public sealed class BitcoinAddressClient(IHttpClientFactory httpClientFactory, ILogger<BitcoinAddressClient> logger)
{
    private const decimal SatoshisPerBitcoin = 100_000_000m;

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<BitcoinAddressClient> _logger = logger;

    /// <summary>获取地址的 BTC 余额。</summary>
    /// <exception cref="FriendlyException">网络失败</exception>
    public async Task<decimal> GetBalanceAsync(string address, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("调用 Blockstream 地址接口");
        try
        {
            using var httpClient = _httpClientFactory.CreateClient("Blockstream");
            var body = await httpClient.GetFromJsonAsync<EsploraAddress>($"address/{Uri.EscapeDataString(address)}", cancellationToken)
                ?? throw new FriendlyException("BTC 地址接口返回为空");
            return (body.ChainStats.Net + body.MempoolStats.Net) / SatoshisPerBitcoin;
        }
        catch (Exception ex) when (ex is not (FriendlyException or OperationCanceledException))
        {
            _logger.LogError(ex, "调用 Blockstream 地址接口失败");
            throw new FriendlyException($"读取 BTC 地址余额失败: {ex.Message}", ex);
        }
    }

    private sealed record EsploraAddress(
        [property: JsonPropertyName("chain_stats")] EsploraStats ChainStats,
        [property: JsonPropertyName("mempool_stats")] EsploraStats MempoolStats);

    private sealed record EsploraStats(
        [property: JsonPropertyName("funded_txo_sum")] long FundedSum,
        [property: JsonPropertyName("spent_txo_sum")] long SpentSum)
    {
        public long Net => FundedSum - SpentSum;
    }
}
