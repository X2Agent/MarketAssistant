using System.Numerics;
using System.Text.Json;

namespace TestMarketAssistant.DataProviders;

/// <summary>公共 RPC 响应桩：按请求内容生成 JSON-RPC 响应，供钱包客户端与资产总览测试共用。</summary>
internal static class WalletRpcStubs
{
    private const string BalanceOfSelector = "0x70a08231";

    public static string Hex(BigInteger value) => "0x" + value.ToString("x64");

    /// <summary>按请求里的 id 逐条生成 JSON-RPC 批量响应；<paramref name="reverse"/> 打乱返回顺序以验证按 id 配对。</summary>
    public static HttpResponseMessage EvmBatchById(HttpRequestMessage request, Func<int, string> resultOf, bool reverse = false)
    {
        using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
        var items = document.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("id").GetInt32())
            .Select(id => JsonRpcResult(id, resultOf(id)))
            .ToList();
        if (reverse)
        {
            items.Reverse();
        }

        return StubHttpHandler.Json($"[{string.Join(',', items)}]");
    }

    /// <summary>
    /// 按调用内容回答 EVM 钱包查询：<c>eth_getBalance</c> 返回原生币（按 <paramref name="nativeDecimals"/> 位小数编码，TRON 为 6），
    /// <c>balanceOf</c> / <c>decimals</c> 按合约查表，表里没有的合约返回 <c>0x</c>（相当于合约不存在）。
    /// </summary>
    public static HttpResponseMessage EvmWallet(
        HttpRequestMessage request, decimal native, IReadOnlyDictionary<string, (decimal Balance, int Decimals)>? tokens = null,
        int nativeDecimals = 18)
    {
        using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
        var items = document.RootElement.EnumerateArray().Select(item =>
        {
            var id = item.GetProperty("id").GetInt32();
            if (item.GetProperty("method").GetString() == "eth_getBalance")
            {
                return JsonRpcResult(id, Hex(ToRaw(native, nativeDecimals)));
            }

            var call = item.GetProperty("params")[0];
            var contract = call.GetProperty("to").GetString()!;
            if (tokens is null || !tokens.TryGetValue(contract, out var token))
            {
                return JsonRpcResult(id, "0x");
            }

            var isBalanceOf = call.GetProperty("data").GetString()!.StartsWith(BalanceOfSelector, StringComparison.Ordinal);
            return JsonRpcResult(id, Hex(isBalanceOf ? ToRaw(token.Balance, token.Decimals) : token.Decimals));
        });
        return StubHttpHandler.Json($"[{string.Join(',', items)}]");
    }

    public static HttpResponseMessage SolanaTokenAccounts(params (string Mint, string Amount)[] accounts) =>
        StubHttpHandler.Json(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            result = new
            {
                context = new { slot = 1 },
                value = accounts.Select(account => new
                {
                    pubkey = "acct",
                    account = new
                    {
                        data = new
                        {
                            program = "spl-token",
                            parsed = new { type = "account", info = new { mint = account.Mint, tokenAmount = new { uiAmountString = account.Amount } } }
                        }
                    }
                })
            }
        }));

    /// <summary>Solana 钱包：<c>getBalance</c> 返回 SOL，Token 程序与 Token-2022 程序各自返回给定账户。</summary>
    public static HttpResponseMessage SolanaWallet(
        HttpRequestMessage request, decimal sol, (string Mint, string Amount)[] tokenAccounts, (string Mint, string Amount)[]? token2022Accounts = null)
    {
        var body = request.Content!.ReadAsStringAsync().Result;
        if (body.Contains("getBalance", StringComparison.Ordinal))
        {
            return StubHttpHandler.Json(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                result = new { context = new { slot = 1 }, value = (long)(sol * 1_000_000_000m) }
            }));
        }

        return body.Contains("TokenzQdBNbLqP5VEhdkAS6EPFLC1PHnBqCXEpPxuEb", StringComparison.Ordinal)
            ? SolanaTokenAccounts(token2022Accounts ?? [])
            : SolanaTokenAccounts(tokenAccounts);
    }

    private static string JsonRpcResult(int id, string result) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });

    private static BigInteger ToRaw(decimal amount, int decimals) => new(amount * (decimal)BigInteger.Pow(10, decimals));
}
