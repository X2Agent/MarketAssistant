using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>某监控地址上的一项非零余额；资产键口径同 <see cref="PortfolioHolding.AssetKey"/>。</summary>
internal sealed record WalletBalance(string AssetKey, decimal Quantity);

/// <summary>
/// 读取监控地址上的余额（只读）。EVM 没有可靠的免费代币发现源，所以只读：原生币、各链主流稳定币（USDT / USDC 原生版）、
/// 以及调用方给出的链上代币（用户的自选）；跨链桥接版稳定币（如 USDC.e）需先加入自选。
/// Solana 取全部 SPL 代币，BTC 取地址余额。
/// TRON 同 EVM 只读 TRX 与 USDT / USDC 的可用余额（不含质押中的 TRX）；其 JSON-RPC 对不存在的合约报错，所以不接受自选代币。
/// 资产键：原生币与主流稳定币用基础币种码（ETH、USDT 等，按币安行情估值），其余代币用 <c>chain:address</c>。
/// </summary>
public sealed class WatchAddressBalanceReader(
    EvmRpcClient evmRpcClient,
    SolanaRpcClient solanaRpcClient,
    BitcoinAddressClient bitcoinAddressClient)
{
    private static readonly Dictionary<string, string> NativeSymbols = new()
    {
        ["ethereum"] = "ETH",
        ["bsc"] = "BNB",
        ["polygon"] = "POL",
        ["arbitrum"] = "ETH",
        ["optimism"] = "ETH",
        ["avalanche"] = "AVAX",
        ["base"] = "ETH",
        ["solana"] = "SOL",
        [WalletAddress.BitcoinChain] = "BTC",
        [WalletAddress.TronChain] = "TRX"
    };

    /// <summary>
    /// 各链原生 USDT / USDC 的合约地址（小写，2026-11-29 逐个链上核对过 symbol 与 decimals）。
    /// TRON 的是 Base58 合约地址对应的 0x 十六进制（USDT 为 TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t，USDC 为 TEkxiTehnzSmSe2XqrBj4w32RUN966rdz8），均为 6 位小数。
    /// </summary>
    private static readonly Dictionary<string, (string Symbol, string Address)[]> Stablecoins = new()
    {
        ["ethereum"] = [("USDT", "0xdac17f958d2ee523a2206206994597c13d831ec7"), ("USDC", "0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48")],
        ["bsc"] = [("USDT", "0x55d398326f99059ff775485246999027b3197955"), ("USDC", "0x8ac76a51cc950d9822d68b83fe1ad97b32cd580d")],
        ["polygon"] = [("USDT", "0xc2132d05d31c914a87c6611c10748aeb04b58e8f"), ("USDC", "0x3c499c542cef5e3811e1192ce70d8cc03d5c3359")],
        ["arbitrum"] = [("USDT", "0xfd086bc7cd5c481dcc9c85ebe478a1c0b69fcbb9"), ("USDC", "0xaf88d065e77c8cc2239327c5edb3a432268e5831")],
        ["optimism"] = [("USDT", "0x94b008aa00579c1307b0ef2c499ad98a8ce58e58"), ("USDC", "0x0b2c639c533813f4aa9d7837caf62653d097ff85")],
        ["avalanche"] = [("USDT", "0x9702230a8ea53601f5cd2dc00fdbc13d4df4a8c7"), ("USDC", "0xb97ef9ef8734c71904d8002f8b6bc66dd9c48a6e")],
        ["base"] = [("USDT", "0xfde4c96c8593536e31f229ea8f37b2ada2699bb2"), ("USDC", "0x833589fcd6edb6e08f4c7c32d4f71b54bda02913")],
        [WalletAddress.TronChain] = [("USDT", "0xa614f803b6fd780986a42c78ec9c7f77e6ded13c"), ("USDC", "0x3487b63d30b5b2c87fb7ffa8bcfade38eaac1abe")]
    };

    /// <param name="wallet">已校验的监控地址</param>
    /// <param name="extraTokens">需要一并查询的链上代币（只对 EVM 地址生效，按链过滤）</param>
    internal async Task<List<WalletBalance>> ReadAsync(
        WalletAddress wallet, IReadOnlyCollection<CryptoAssetRef> extraTokens, CancellationToken cancellationToken = default)
    {
        var balances = wallet.Chain switch
        {
            WalletAddress.BitcoinChain => [new WalletBalance("BTC", await bitcoinAddressClient.GetBalanceAsync(wallet.Address, cancellationToken))],
            "solana" => await ReadSolanaAsync(wallet.Address, cancellationToken),
            _ => await ReadEvmAsync(wallet, extraTokens, cancellationToken)
        };

        return [.. balances.Where(balance => balance.Quantity > 0)];
    }

    private async Task<List<WalletBalance>> ReadSolanaAsync(string address, CancellationToken cancellationToken)
    {
        var solana = await solanaRpcClient.GetBalancesAsync(address, cancellationToken);
        return
        [
            new WalletBalance(NativeSymbols["solana"], solana.Sol),
            .. solana.Tokens.Select(token => new WalletBalance(CryptoAssetRef.Parse($"solana:{token.Key}").Key, token.Value))
        ];
    }

    private async Task<List<WalletBalance>> ReadEvmAsync(
        WalletAddress wallet, IReadOnlyCollection<CryptoAssetRef> extraTokens, CancellationToken cancellationToken)
    {
        // 合约地址（小写）→ 资产键；主流稳定币先入表，自选里重复的同一合约不再另算一遍，避免重复计价
        var assetKeys = Stablecoins[wallet.Chain].ToDictionary(token => token.Address, token => token.Symbol, StringComparer.Ordinal);
        foreach (var token in extraTokens.Where(token => token.Chain == wallet.Chain))
        {
            assetKeys.TryAdd(token.Address!, token.Key);
        }

        var evm = await evmRpcClient.GetBalancesAsync(wallet.Chain, wallet.RpcAddress, [.. assetKeys.Keys], cancellationToken);
        return
        [
            new WalletBalance(NativeSymbols[wallet.Chain], evm.Native),
            .. evm.Tokens.Select(token => new WalletBalance(assetKeys[token.Key], token.Value))
        ];
    }
}
