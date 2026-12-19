using System.Globalization;
using System.Security.Cryptography;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// OKX v5 API 鉴权：<c>OK-ACCESS-KEY</c> / <c>OK-ACCESS-SIGN</c> / <c>OK-ACCESS-TIMESTAMP</c> / <c>OK-ACCESS-PASSPHRASE</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>签名串是 <c>timestamp + method + requestPath + body</c>，签名结果是 Base64（不是 hex）</b>——
/// 与币安的 HMAC-hex 不同，写错不会报"签名算法错误"，只会得到 <c>50113 Invalid Sign</c>，很难从日志看出原因。
/// </para>
/// <para>
/// <b>时间戳用 ISO8601 带毫秒与 Z</b>（如 <c>2020-12-08T09:08:57.715Z</c>），且必须在服务器时间的 ±30 秒内，
/// 否则 <c>50102 Timestamp request expired</c>。这里与币安一样先同步服务器时间再签名。
/// </para>
/// <para>
/// <b>模拟盘靠请求头 <c>x-simulated-trading: 1</c> 区分</b>，域名与实盘相同。漏掉这个头就是真钱下单，
/// 所以它由本服务按交易模式决定，不接受调用方临时指定。
/// </para>
/// </remarks>
public sealed class OkxAuthService(
    ITradingCredentialStore credentialStore,
    TradingMode mode,
    IHttpClientFactory httpClientFactory,
    ILogger<OkxAuthService> logger)
{
    private const string HttpClientName = "Okx";
    private const string TimePath = "/api/v5/public/time";

    /// <summary>凭证里的 Passphrase 存放在 SecretKey 之后，用固定分隔符拼接。</summary>
    /// <remarks>
    /// <see cref="ITradingCredentialStore"/> 只有两段（ApiKey / SecretKey），而 OKX 需要三段。
    /// 把 passphrase 拼在 secret 后面是最小的改动，代价是任何拆分这段凭证的代码都必须用 <see cref="SplitSecret"/>。
    /// </remarks>
    public const char PassphraseSeparator = '\u001F';

    private static readonly TimeSpan ServerTimeSyncInterval = TimeSpan.FromMinutes(30);

    private long _serverTimeOffsetMs;
    private DateTime _lastSyncTime = DateTime.MinValue;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    /// <summary>模拟盘：实盘合约之外的模式都发到模拟盘。OKX 只有合约，所以这里只有一种判断。</summary>
    public bool IsSimulated => mode != TradingMode.LiveFutures;

    public bool IsConfigured
    {
        get
        {
            var (apiKey, secretKey, passphrase) = CurrentCredentials();
            return !string.IsNullOrEmpty(apiKey) && !string.IsNullOrEmpty(secretKey) && !string.IsNullOrEmpty(passphrase);
        }
    }

    /// <summary>把界面上三个输入框拼成存储用的两段。</summary>
    public static string CombineSecret(string secretKey, string passphrase) =>
        secretKey + PassphraseSeparator + passphrase;

    /// <summary>从存储的两段里拆出 secret 与 passphrase；没有分隔符时视为未配置 passphrase。</summary>
    public static (string SecretKey, string Passphrase) SplitSecret(string stored)
    {
        var index = stored.IndexOf(PassphraseSeparator);
        return index < 0 ? (stored, string.Empty) : (stored[..index], stored[(index + 1)..]);
    }

    /// <summary>
    /// 为请求加上鉴权头。<paramref name="requestPath"/> 必须含 query（签名覆盖它），
    /// <paramref name="body"/> 对 GET 传空串、对 POST 传与实际发送完全一致的内容。
    /// </summary>
    public async Task AddAuthHeadersAsync(
        HttpRequestMessage request, string requestPath, string body, CancellationToken cancellationToken = default)
    {
        var (apiKey, secretKey, passphrase) = CurrentCredentials();
        EnsureConfigured(apiKey, secretKey, passphrase);

        var timestamp = await GetAdjustedTimestampAsync(cancellationToken);
        var signature = Sign(timestamp, request.Method.Method, requestPath, body, secretKey);

        request.Headers.Add("OK-ACCESS-KEY", apiKey);
        request.Headers.Add("OK-ACCESS-SIGN", signature);
        request.Headers.Add("OK-ACCESS-TIMESTAMP", timestamp);
        request.Headers.Add("OK-ACCESS-PASSPHRASE", passphrase);

        if (IsSimulated)
            request.Headers.Add("x-simulated-trading", "1");
    }

    /// <summary>
    /// OKX 签名：<c>Base64(HMAC-SHA256(timestamp + method + requestPath + body, secret))</c>。
    /// </summary>
    /// <remarks>
    /// 时间戳格式必须是 ISO8601 带毫秒与 Z；这里不取系统默认格式，避免区域设置差异。
    /// </remarks>
    internal static string Sign(string timestamp, string method, string requestPath, string body, string secretKey)
    {
        var payload = timestamp + method.ToUpperInvariant() + requestPath + body;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    private (string ApiKey, string SecretKey, string Passphrase) CurrentCredentials()
    {
        var (apiKey, stored) = credentialStore.GetCredentials(TradingVenue.Okx, mode);
        var (secretKey, passphrase) = SplitSecret(stored);
        return (apiKey, secretKey, passphrase);
    }

    /// <summary>与 OKX 服务器同步后的时间戳（ISO8601 毫秒 + Z）；同步失败降级到本地时间。</summary>
    private async Task<string> GetAdjustedTimestampAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastSyncTime < ServerTimeSyncInterval && _lastSyncTime != DateTime.MinValue)
            return FormatTimestamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Interlocked.Read(ref _serverTimeOffsetMs));

        await SynchronizeServerTimeAsync(cancellationToken);
        return FormatTimestamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Interlocked.Read(ref _serverTimeOffsetMs));
    }

    internal static string FormatTimestamp(long unixMilliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private async Task SynchronizeServerTimeAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastSyncTime < ServerTimeSyncInterval && _lastSyncTime != DateTime.MinValue)
            return;

        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            if (DateTime.UtcNow - _lastSyncTime < ServerTimeSyncInterval && _lastSyncTime != DateTime.MinValue)
                return;

            using var httpClient = httpClientFactory.CreateClient(HttpClientName);
            var localBefore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var response = await httpClient.GetAsync(TimePath, cancellationToken);
            var localAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("同步 OKX 服务器时间失败：HTTP {StatusCode}，降级使用本地时间", (int)response.StatusCode);
                return;
            }

            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            // 响应形如 {"code":"0","data":[{"ts":"1700000000000"}]}
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            var tsText = document.RootElement.GetProperty("data")[0].GetProperty("ts").GetString();
            if (!long.TryParse(tsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var serverTime) || serverTime <= 0)
            {
                logger.LogWarning("解析 OKX 服务器时间响应失败，降级使用本地时间");
                return;
            }

            var localMidpoint = (localBefore + localAfter) / 2;
            Interlocked.Exchange(ref _serverTimeOffsetMs, serverTime - localMidpoint);
            _lastSyncTime = DateTime.UtcNow;
            logger.LogInformation("已同步 OKX 服务器时间，偏移量 {Offset}ms", serverTime - localMidpoint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 同步失败不阻塞签名（偏移量保持 0 或上一次值）；真正过期时 OKX 会返回 50102，由调用方看到
            logger.LogWarning(ex, "同步 OKX 服务器时间异常，降级使用本地时间");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private static void EnsureConfigured(string apiKey, string secretKey, string passphrase)
    {
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(secretKey) || string.IsNullOrEmpty(passphrase))
        {
            throw new InvalidOperationException(
                "OKX API Key / Secret Key / Passphrase 未完整配置，请在交易台「策略运行」页签的「API 密钥设置」中配置");
        }
    }
}
