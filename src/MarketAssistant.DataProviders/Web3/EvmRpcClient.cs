using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// EVM 兼容地址（含 TRON）在某条链上的余额。<see cref="Tokens"/> 的键为小写合约地址，数量已按代币自己的 decimals 换算；
/// 合约不存在或不是 ERC-20（调用返回空）的代币不出现。
/// </summary>
public sealed record EvmAddressBalances(decimal Native, IReadOnlyDictionary<string, decimal> Tokens);

/// <summary>
/// EVM 公共 JSON-RPC 客户端（publicnode，免 Key）：一次批量请求取地址的原生币余额，
/// 加上若干 ERC-20 的 <c>balanceOf</c> 与 <c>decimals</c>。实测七条链都支持 300 条以内的批量请求；
/// <c>decimals</c> 必须逐个读取（BSC 的 USDT / USDC 是 18 位，其余链多为 6 位）。
/// TRON 走 publicnode 的 EVM 兼容接口（路径必须带 <c>/jsonrpc</c>），原生币 TRX 只有 6 位小数，
/// 且对不存在的合约返回错误而不是 <c>0x</c>（实测 "Smart contract is not exist."），所以代币只能传已确认存在的合约。
/// 查询公共 RPC 会让服务商看到“IP—地址”的对应关系。
/// </summary>
public sealed class EvmRpcClient(IHttpClientFactory httpClientFactory, ILogger<EvmRpcClient> logger)
{
    private const string BalanceOfSelector = "0x70a08231";
    private const string DecimalsSelector = "0x313ce567";
    private const int EvmNativeDecimals = 18;
    private const int TronNativeDecimals = 6;

    /// <summary>decimal 能精确表示的最大小数位数；超过它的合约无法换算，按"不是正常代币"处理。</summary>
    private const int MaxTokenDecimals = 28;

    private static readonly BigInteger MaxDecimalValue = new(decimal.MaxValue);

    private static readonly Dictionary<string, string> Endpoints = new()
    {
        ["ethereum"] = "https://ethereum-rpc.publicnode.com",
        ["bsc"] = "https://bsc-rpc.publicnode.com",
        ["polygon"] = "https://polygon-bor-rpc.publicnode.com",
        ["arbitrum"] = "https://arbitrum-one-rpc.publicnode.com",
        ["optimism"] = "https://optimism-rpc.publicnode.com",
        ["avalanche"] = "https://avalanche-c-chain-rpc.publicnode.com",
        ["base"] = "https://base-rpc.publicnode.com",
        [WalletAddress.TronChain] = "https://tron-rpc.publicnode.com/jsonrpc"
    };

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<EvmRpcClient> _logger = logger;

    /// <summary>
    /// 读取地址的原生币与指定代币余额。
    /// </summary>
    /// <param name="chain">规范链名（EVM 七链之一或 tron）</param>
    /// <param name="address">已校验的 0x 十六进制地址：EVM 为小写地址，TRON 传 <see cref="WalletAddress.RpcAddress"/></param>
    /// <param name="tokenAddresses">已校验的小写代币合约地址（0x 十六进制）</param>
    /// <exception cref="FriendlyException">网络失败或 RPC 返回错误</exception>
    public async Task<EvmAddressBalances> GetBalancesAsync(
        string chain, string address, IReadOnlyList<string> tokenAddresses, CancellationToken cancellationToken = default)
    {
        var holder = address[2..].PadLeft(64, '0');
        var requests = new List<object> { Request(0, "eth_getBalance", address, "latest") };
        for (var index = 0; index < tokenAddresses.Count; index++)
        {
            requests.Add(Request(1 + 2 * index, "eth_call", new { to = tokenAddresses[index], data = BalanceOfSelector + holder }, "latest"));
            requests.Add(Request(2 + 2 * index, "eth_call", new { to = tokenAddresses[index], data = DecimalsSelector }, "latest"));
        }

        var results = await PostBatchAsync(chain, requests, cancellationToken);
        var tokens = new Dictionary<string, decimal>(StringComparer.Ordinal);
        for (var index = 0; index < tokenAddresses.Count; index++)
        {
            var balanceHex = results[1 + 2 * index];
            var decimalsHex = results[2 + 2 * index];
            if (IsEmpty(balanceHex) || IsEmpty(decimalsHex))
            {
                continue;
            }

            // 合约返回什么都不可信（自选里可以加任意合约）：decimals 过大会让 BigInteger.Pow 耗尽内存、强转 int 溢出，
            // 换算后超出 decimal 范围会抛 OverflowException。这些都按"不是正常代币"跳过，不能拖垮整条链的余额读取
            var balance = ParseHex(balanceHex);
            var decimals = ParseHex(decimalsHex);
            if (decimals > MaxTokenDecimals || balance / BigInteger.Pow(10, (int)decimals) > MaxDecimalValue)
            {
                continue;
            }

            tokens[tokenAddresses[index]] = Scale(balance, (int)decimals);
        }

        var nativeDecimals = chain == WalletAddress.TronChain ? TronNativeDecimals : EvmNativeDecimals;
        return new EvmAddressBalances(Scale(ParseHex(results[0]), nativeDecimals), tokens);
    }

    private async Task<Dictionary<int, string>> PostBatchAsync(string chain, List<object> requests, CancellationToken cancellationToken)
    {
        _logger.LogDebug("调用 EVM 公共 RPC: {Chain}，{Count} 条请求", chain, requests.Count);
        var chainName = WalletAddress.ToChainDisplayName(chain);
        List<JsonRpcItem>? items;
        try
        {
            using var httpClient = _httpClientFactory.CreateClient("EvmRpc");
            using var response = await httpClient.PostAsJsonAsync(Endpoints[chain], requests, cancellationToken);
            response.EnsureSuccessStatusCode();
            items = await response.Content.ReadFromJsonAsync<List<JsonRpcItem>>(cancellationToken);
        }
        catch (Exception ex) when (ex is not (FriendlyException or OperationCanceledException))
        {
            _logger.LogError(ex, "调用 EVM 公共 RPC 失败: {Chain}", chain);
            throw new FriendlyException($"读取 {chainName} 地址余额失败: {ex.Message}", ex);
        }

        if (items is null || items.Count != requests.Count)
        {
            throw new FriendlyException($"{chainName} 公共 RPC 返回的批量结果不完整");
        }

        if (items.FirstOrDefault(item => item.Error is not null) is { Error: { } error })
        {
            throw new FriendlyException($"{chainName} 公共 RPC 返回错误：{error.Message}");
        }

        // result 为 null 又没有 error 是残缺响应：合约不存在时 eth_call 返回的是 "0x"，不是 null。
        // 不能把它当成 "0x"，否则原生币余额会被静默读成 0
        return items.ToDictionary(
            item => item.Id,
            item => item.Result ?? throw new FriendlyException($"{chainName} 公共 RPC 返回的批量结果不完整"));
    }

    private static object Request(int id, string method, params object[] parameters) =>
        new { jsonrpc = "2.0", id, method, @params = parameters };

    private static bool IsEmpty(string hex) => hex == "0x";

    /// <summary>十六进制整数转大整数；前补 0 避免首位 ≥ 8 时被当作负数。</summary>
    private static BigInteger ParseHex(string hex) =>
        IsEmpty(hex) ? BigInteger.Zero : BigInteger.Parse("0" + hex[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static decimal Scale(BigInteger raw, int decimals)
    {
        var divisor = BigInteger.Pow(10, decimals);
        var whole = BigInteger.DivRem(raw, divisor, out var remainder);
        return (decimal)whole + (decimal)remainder / (decimal)divisor;
    }

    private sealed record JsonRpcItem(int Id, string? Result, JsonRpcError? Error);

    private sealed record JsonRpcError(string? Message);
}
