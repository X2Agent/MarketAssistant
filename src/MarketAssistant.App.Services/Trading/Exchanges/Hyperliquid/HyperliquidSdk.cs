using System.Net;
using CryptoExchange.Net.Objects;
using HyperLiquid.Net;
using HyperLiquid.Net.Clients;
using HyperLiquid.Net.Enums;
using HyperLiquid.Net.Objects.Options;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// HyperLiquid.Net 的接入点：创建客户端，并把 SDK 的结果翻译成资金安全链认识的异常形状。
/// </summary>
/// <remarks>
/// 资金安全链（<c>TradeExecutor</c>）只靠异常形状判断「订单有没有可能已落地」：
/// 没有内层异常的 <see cref="FriendlyException"/> = 交易所明确拒绝，订单一定没有落地；
/// 其余（带内层异常，或非 <see cref="FriendlyException"/>）= 结果未知，转入按 cloid 回查并冻结自动重试。
/// 所有 SDK 失败都经 <see cref="Verify"/> / <see cref="Unwrap{T}"/> 翻译，适配器里不要直接读 <c>result.Error</c> 抛异常。
/// </remarks>
internal static class HyperliquidSdk
{
    /// <summary>交易专用命名 HttpClient：必须禁用对非幂等请求的自动重试（见 BusinessServiceCollectionExtensions.HttpClients）。</summary>
    public const string HttpClientName = "HyperliquidTrading";

    public static HyperLiquidEnvironment EnvironmentOf(TradingMode mode) => mode switch
    {
        TradingMode.LiveFutures => HyperLiquidEnvironment.Live,
        TradingMode.FuturesTestnet => HyperLiquidEnvironment.Testnet,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Hyperliquid 只有永续：主网（LiveFutures）与测试网（FuturesTestnet）")
    };

    /// <param name="rateLimiterEnabled">SDK 的限流窗口是进程级共享的；桩 HTTP 的测试并发时会互相卡住数十秒，只有测试关闭它。</param>
    public static HyperLiquidRestClient CreateClient(
        HyperLiquidEnvironment environment,
        HttpClient httpClient,
        ILoggerFactory loggerFactory,
        bool rateLimiterEnabled = true) =>
        new(httpClient, loggerFactory, Options.Create(new HyperLiquidRestOptions
        {
            Environment = environment,
            RateLimiterEnabled = rateLimiterEnabled,
            // SDK 默认给每笔订单附带 0.01% 的 builder fee（付给库作者）；本应用不向任何第三方付费，必须显式置 0
            BuilderFeePercentage = 0
        }));

    /// <summary>统一账户 / 组合保证金下永续余额与保证金口径不同，应用只在标准账户模式下交易。</summary>
    public static bool IsTradable(UserAbstractionState state) =>
        state is UserAbstractionState.Default or UserAbstractionState.Disabled;

    /// <summary>账户不在标准模式时抛出明确拒绝（保存凭证与每次下单前共用）。</summary>
    public static async Task EnsureTradableAccountAsync(
        HyperLiquidRestClient client,
        string accountAddress,
        CancellationToken cancellationToken)
    {
        var state = (await client.FuturesApi.Account.GetUserAbstractionStateAsync(accountAddress, cancellationToken)
            .ConfigureAwait(false)).Unwrap("查询账户模式");

        if (!IsTradable(state))
            throw new FriendlyException(
                $"该 Hyperliquid 账户处于 {state} 模式（统一账户 / 组合保证金），应用只能读取、不能在其下下单；Hyperliquid 新账户默认是统一账户，请在网页的 Account Type 中切换为 Manual，或换用专用账户");
    }

    /// <summary>失败即抛，成功返回数据。</summary>
    public static T Unwrap<T>(this HttpResult<T> result, string action)
    {
        if (!result.Success)
            throw Failure(action, result.Error, result.ResponseStatusCode);

        return result.Data;
    }

    /// <summary>失败即抛（无返回数据的写操作）。</summary>
    public static void Verify(this HttpResult result, string action)
    {
        if (!result.Success)
            throw Failure(action, result.Error, result.ResponseStatusCode);
    }

    private static FriendlyException Failure(string action, Error error, HttpStatusCode? statusCode)
    {
        var message = $"Hyperliquid {action}失败：{error.Message}";
        return IsOutcomeUnknown(error, statusCode)
            ? new FriendlyException(message, new HttpRequestException(error.Message, error.Exception))
            : new FriendlyException(message);
    }

    /// <summary>
    /// 请求可能已被交易所处理却没拿到明确结果：传输失败、超时、解析失败、5xx / 408。
    /// 参数错误、缺凭证、限流，以及 HTTP 200 / 4xx 下交易所返回的业务拒绝，都是明确未落地。
    /// </summary>
    private static bool IsOutcomeUnknown(Error error, HttpStatusCode? statusCode) => error switch
    {
        ArgumentError or NoApiCredentialsError or BaseRateLimitError => false,
        ServerError => statusCode is >= HttpStatusCode.InternalServerError or HttpStatusCode.RequestTimeout,
        _ => true
    };
}
