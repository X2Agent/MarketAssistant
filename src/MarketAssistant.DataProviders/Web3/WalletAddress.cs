using System.Numerics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// 监控地址（只读）：EVM 七链、Solana、BTC 与 TRON。校验只在 <see cref="Parse"/> 做一次，下游以强类型流转。
/// BTC 与 TRON 不属于链上代币资产的八条链（<see cref="ChainRegistry"/>），只用于监控地址。
/// </summary>
public readonly record struct WalletAddress(string Chain, string Address)
{
    public const string BitcoinChain = "bitcoin";
    public const string TronChain = "tron";

    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    private static readonly Regex BitcoinLegacyPattern = new("^[13][1-9A-HJ-NP-Za-km-z]{25,34}$", RegexOptions.Compiled);
    private static readonly Regex BitcoinSegwitPattern = new("^bc1[ac-hj-np-z02-9]{39,59}$", RegexOptions.Compiled);

    /// <summary>可监控的链：八条主流链加 BTC 与 TRON。</summary>
    public static IEnumerable<string> SupportedChains => ChainRegistry.SupportedChains.Append(BitcoinChain).Append(TronChain);

    /// <summary>界面显示名：链名加缩写地址，如 <c>Ethereum 0x1234…abcd</c>。</summary>
    public string DisplayName => $"{ToChainDisplayName(Chain)} {Address[..6]}…{Address[^4..]}";

    /// <summary>
    /// 公共 RPC 使用的 0x 十六进制地址：EVM 原样返回；TRON 为 Base58 地址去掉 0x41 前缀与校验位后的 20 字节账户哈希。
    /// </summary>
    public string RpcAddress => Chain == TronChain ? "0x" + Convert.ToHexStringLower(DecodeTron(Address)![1..]) : Address;

    /// <summary>规范链名转界面显示名（BTC 与 TRON 不在 <see cref="ChainRegistry"/> 中，单独处理）。</summary>
    public static string ToChainDisplayName(string canonicalChain) => canonicalChain switch
    {
        BitcoinChain => "Bitcoin",
        TronChain => "TRON",
        _ => ChainRegistry.ToDisplayName(canonicalChain)
    };

    /// <summary>
    /// 校验并规范化：EVM 地址转小写，Solana、BTC 与 TRON 保持原样；链名或地址不合法抛 <see cref="FriendlyException"/>。
    /// </summary>
    public static WalletAddress Parse(string chain, string address)
    {
        var canonical = chain.Trim().ToLowerInvariant() switch
        {
            BitcoinChain or "btc" => BitcoinChain,
            TronChain or "trx" => TronChain,
            _ => ChainRegistry.Normalize(chain)
        };
        address = address.Trim();

        if (canonical == BitcoinChain)
        {
            return BitcoinLegacyPattern.IsMatch(address) || BitcoinSegwitPattern.IsMatch(address)
                ? new WalletAddress(canonical, address)
                : throw new FriendlyException($"无效的 BTC 地址：{address}");
        }

        if (canonical == TronChain)
        {
            return DecodeTron(address) is not null
                ? new WalletAddress(canonical, address)
                : throw new FriendlyException($"无效的 TRON 地址：{address}");
        }

        if (!ChainRegistry.IsSupported(canonical))
        {
            throw new FriendlyException($"暂不支持的链：{canonical}，支持：{string.Join("、", SupportedChains)}");
        }

        if (!ChainRegistry.IsEvm(canonical))
        {
            return CryptoAssetRef.IsSolanaAddress(address)
                ? new WalletAddress(canonical, address)
                : throw new FriendlyException($"无效的 Solana 地址：{address}");
        }

        return CryptoAssetRef.IsEvmAddress(address)
            ? new WalletAddress(canonical, address.ToLowerInvariant())
            : throw new FriendlyException($"无效的 {canonical} 地址：{address}");
    }

    /// <summary>
    /// TRON 地址（34 位 Base58Check）解码为 21 字节：0x41 前缀加 20 字节账户哈希。
    /// 长度、字符集、前缀与双 SHA-256 校验位任一不符返回 null。
    /// </summary>
    private static byte[]? DecodeTron(string address)
    {
        if (address.Length != 34)
        {
            return null;
        }

        var number = BigInteger.Zero;
        foreach (var character in address)
        {
            var digit = Base58Alphabet.IndexOf(character);
            if (digit < 0)
            {
                return null;
            }

            number = number * 58 + digit;
        }

        var bytes = number.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length != 25 || bytes[0] != 0x41)
        {
            return null;
        }

        var checksum = SHA256.HashData(SHA256.HashData(bytes[..21]));
        return bytes.AsSpan(21).SequenceEqual(checksum.AsSpan(0, 4)) ? bytes[..21] : null;
    }
}
