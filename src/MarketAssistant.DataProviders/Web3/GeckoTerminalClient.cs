using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>一根 GeckoTerminal K 线；成交量为美元成交额（请求时指定了 currency=usd）。</summary>
public sealed record GeckoTerminalCandle(
    DateTimeOffset Time, decimal Open, decimal High, decimal Low, decimal Close, decimal VolumeUsd);

/// <summary>
/// GeckoTerminal 客户端：链上交易对 OHLCV（K 线）。免费公开接口，无需 API Key。
/// 实测限速远低于文档标称：空闲后只能连发 3–4 次，持续约 7–8 次/分钟，限流由宿主注册的令牌桶承担。
/// </summary>
public sealed class GeckoTerminalClient(IHttpClientFactory httpClientFactory, ILogger<GeckoTerminalClient> logger)
{
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<GeckoTerminalClient> _logger = logger;

    /// <summary>
    /// 获取交易对的 OHLCV，返回按时间升序的 K 线；交易对未被收录（404）返回空列表。
    /// </summary>
    /// <param name="chain">规范链名（须为 <see cref="ChainRegistry.IsSupported"/> 的八条主流链）</param>
    /// <param name="poolAddress">交易对地址；Curve 类复合地址只取第一段</param>
    /// <param name="tokenAddress">目标代币地址，保证价格是该代币而不是池里另一侧</param>
    /// <param name="timeframe">day / hour / minute</param>
    /// <param name="aggregate">聚合倍数，day×1、hour×{1,4,12}、minute×{1,5,15}</param>
    /// <param name="limit">根数，上限 1000</param>
    /// <exception cref="FriendlyException">接口限流（429）或网络失败</exception>
    public async Task<List<GeckoTerminalCandle>> GetOhlcvAsync(
        string chain, string poolAddress, string tokenAddress, string timeframe, int aggregate, int limit,
        CancellationToken cancellationToken = default)
    {
        var network = ChainRegistry.ToGeckoTerminalNetwork(chain);
        var pool = poolAddress.Split('-')[0];
        var url = $"networks/{network}/pools/{pool}/ohlcv/{timeframe}?aggregate={aggregate}&limit={limit}&currency=usd&token={tokenAddress}";
        _logger.LogDebug("调用 GeckoTerminal K 线: {Network} {Pool} {Timeframe}×{Aggregate}", network, pool, timeframe, aggregate);

        try
        {
            using var httpClient = _httpClientFactory.CreateClient("GeckoTerminal");
            using var response = await httpClient.GetAsync(url, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return [];
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new FriendlyException("链上 K 线接口限流，请稍后再试");
            }

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<GeckoTerminalOhlcvResponse>(cancellationToken);
            return ToCandles(body);
        }
        catch (Exception ex) when (ex is not (FriendlyException or OperationCanceledException))
        {
            _logger.LogError(ex, "调用 GeckoTerminal K 线失败: {Network} {Pool}", network, pool);
            throw new FriendlyException($"获取链上 K 线失败: {ex.Message}", ex);
        }
    }

    /// <summary>接口按最新在前返回，这里翻转为升序；不足 6 个数值的畸形行跳过。</summary>
    private static List<GeckoTerminalCandle> ToCandles(GeckoTerminalOhlcvResponse? body)
    {
        var rows = body?.Data?.Attributes?.OhlcvList ?? [];
        var candles = new List<GeckoTerminalCandle>(rows.Count);
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (row.Length < 6)
            {
                continue;
            }

            candles.Add(new GeckoTerminalCandle(
                DateTimeOffset.FromUnixTimeSeconds((long)row[0]),
                (decimal)row[1], (decimal)row[2], (decimal)row[3], (decimal)row[4], (decimal)row[5]));
        }

        return candles;
    }
}

public class GeckoTerminalOhlcvResponse
{
    [JsonPropertyName("data")]
    public GeckoTerminalOhlcvData? Data { get; set; }
}

public class GeckoTerminalOhlcvData
{
    [JsonPropertyName("attributes")]
    public GeckoTerminalOhlcvAttributes? Attributes { get; set; }
}

public class GeckoTerminalOhlcvAttributes
{
    /// <summary>每行 [秒级时间戳, 开, 高, 低, 收, 成交量]，最新在前；数值可能是科学计数法。</summary>
    [JsonPropertyName("ohlcv_list")]
    public List<double[]>? OhlcvList { get; set; }
}
