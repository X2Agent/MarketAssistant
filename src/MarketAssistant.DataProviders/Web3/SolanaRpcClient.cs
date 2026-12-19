using System.Globalization;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>Solana 地址的余额。<see cref="Tokens"/> 的键为代币 mint（区分大小写），同一 mint 的多个账户已合并，数量为 0 的不出现。</summary>
public sealed record SolanaAddressBalances(decimal Sol, IReadOnlyDictionary<string, decimal> Tokens);

/// <summary>
/// Solana 公共 RPC 客户端（api.mainnet-beta.solana.com，免 Key）：SOL 余额与全部 SPL 代币（含 Token-2022）。
/// 实测该主机不接受批量请求（429），publicnode 则拒绝 <c>getTokenAccountsByOwner</c>（403），所以逐个请求。
/// 查询公共 RPC 会让服务商看到“IP—地址”的对应关系。
/// </summary>
public sealed class SolanaRpcClient(IHttpClientFactory httpClientFactory, ILogger<SolanaRpcClient> logger)
{
    private const string TokenProgramId = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA";
    private const string Token2022ProgramId = "TokenzQdBNbLqP5VEhdkAS6EPFLC1PHnBqCXEpPxuEb";
    private const decimal LamportsPerSol = 1_000_000_000m;

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger<SolanaRpcClient> _logger = logger;

    /// <exception cref="FriendlyException">网络失败或 RPC 返回错误</exception>
    public async Task<SolanaAddressBalances> GetBalancesAsync(string address, CancellationToken cancellationToken = default)
    {
        var balance = await CallAsync<BalanceResult>("getBalance", [address], cancellationToken);

        var tokens = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var programId in new[] { TokenProgramId, Token2022ProgramId })
        {
            var accounts = await CallAsync<TokenAccountsResult>(
                "getTokenAccountsByOwner", [address, new { programId }, new { encoding = "jsonParsed" }], cancellationToken);
            foreach (var info in accounts.Value.Select(account => account.Account.Data.Parsed.Info))
            {
                var amount = decimal.Parse(info.TokenAmount.UiAmountString, CultureInfo.InvariantCulture);
                if (amount > 0)
                {
                    tokens[info.Mint] = tokens.GetValueOrDefault(info.Mint) + amount;
                }
            }
        }

        return new SolanaAddressBalances(balance.Value / LamportsPerSol, tokens);
    }

    private async Task<TResult> CallAsync<TResult>(string method, object[] parameters, CancellationToken cancellationToken)
        where TResult : class
    {
        _logger.LogDebug("调用 Solana 公共 RPC: {Method}", method);
        RpcResponse<TResult>? body;
        try
        {
            using var httpClient = _httpClientFactory.CreateClient("SolanaRpc");
            using var response = await httpClient.PostAsJsonAsync(
                string.Empty, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, cancellationToken);
            response.EnsureSuccessStatusCode();
            body = await response.Content.ReadFromJsonAsync<RpcResponse<TResult>>(cancellationToken);
        }
        catch (Exception ex) when (ex is not (FriendlyException or OperationCanceledException))
        {
            _logger.LogError(ex, "调用 Solana 公共 RPC 失败: {Method}", method);
            throw new FriendlyException($"读取 Solana 地址余额失败: {ex.Message}", ex);
        }

        return body?.Result is { } result
            ? result
            : throw new FriendlyException($"Solana 公共 RPC 返回错误：{body?.Error?.Message ?? "响应为空"}");
    }

    private sealed record RpcResponse<TResult>(TResult? Result, RpcError? Error)
        where TResult : class;

    private sealed record RpcError(string? Message);

    private sealed record BalanceResult(long Value);

    private sealed record TokenAccountsResult(List<TokenAccount> Value);

    private sealed record TokenAccount(AccountData Account);

    private sealed record AccountData(ParsedData Data);

    private sealed record ParsedData(ParsedContent Parsed);

    private sealed record ParsedContent(TokenInfo Info);

    private sealed record TokenInfo(string Mint, TokenAmount TokenAmount);

    private sealed record TokenAmount(string UiAmountString);
}
