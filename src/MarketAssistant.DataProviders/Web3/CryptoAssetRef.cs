namespace MarketAssistant.DataProviders.Web3;

/// <summary>加密资产种类。</summary>
public enum CryptoAssetKind
{
    /// <summary>币安现货交易对，规范键如 <c>BTCUSDT</c>。</summary>
    CexSpot,

    /// <summary>DEX 链上代币，规范键为 <c>{chain}:{address}</c>。</summary>
    ChainToken
}

/// <summary>
/// 加密资产的规范身份。下游以 <see cref="Key"/> 字符串流转；只有点名放行的入口调用 <see cref="Parse"/> 并分叉，
/// 其余路径因 <see cref="CryptoSymbolConverter.ToBinanceFormat"/> 对含 ':' 的输入抛错而默认拒绝。
/// </summary>
public readonly record struct CryptoAssetRef(CryptoAssetKind Kind, string Key, string? Chain, string? Address)
{
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const string HexDigits = "0123456789abcdefABCDEF";

    /// <summary>规范键是否为链上代币（纯字符串判断，不校验格式）。</summary>
    public static bool IsChainToken(string code) => code.Contains(':');

    /// <summary>文本是否像一个合约地址（EVM 0x 开头 40 位十六进制，或 32–44 位 base58）。</summary>
    public static bool IsContractAddress(string text) => IsEvmAddress(text) || IsSolanaAddress(text);

    /// <summary>
    /// 唯一解析点：含 ':' 按 <c>{chain}:{address}</c> 校验链名与地址并规范化（EVM 地址转小写，Solana 保持大小写）；
    /// 否则按币安交易对归一。输入非法抛 <see cref="FriendlyException"/>。
    /// </summary>
    public static CryptoAssetRef Parse(string code)
    {
        var separatorIndex = code.IndexOf(':');
        if (separatorIndex < 0)
        {
            return new CryptoAssetRef(CryptoAssetKind.CexSpot, CryptoSymbolConverter.ToBinanceFormat(code), null, null);
        }

        var chain = ChainRegistry.Normalize(code[..separatorIndex]);
        if (!ChainRegistry.IsSupported(chain))
        {
            throw new FriendlyException($"暂不支持的链：{chain}，支持：{string.Join("、", ChainRegistry.SupportedChains)}");
        }

        var address = code[(separatorIndex + 1)..].Trim();
        if (ChainRegistry.IsEvm(chain))
        {
            if (!IsEvmAddress(address))
            {
                throw new FriendlyException($"无效的 {chain} 合约地址：{address}");
            }

            address = address.ToLowerInvariant();
        }
        else if (!IsSolanaAddress(address))
        {
            throw new FriendlyException($"无效的 Solana 代币地址：{address}");
        }

        return new CryptoAssetRef(CryptoAssetKind.ChainToken, $"{chain}:{address}", chain, address);
    }

    /// <summary>界面显示用的短码：币安交易对原样，链上代币显示 <c>0x6982…1933</c> / <c>EPjF…Dt1v</c>。</summary>
    public string DisplayCode => Kind == CryptoAssetKind.CexSpot
        ? Key
        : $"{Address![..(ChainRegistry.IsEvm(Chain!) ? 6 : 4)]}…{Address[^4..]}";

    /// <summary>任意规范键的展示码：币安交易对原样，链上代币缩写。界面绑定统一走此入口，避免各处自行判断资产种类。</summary>
    public static string ToDisplayCode(string code) => IsChainToken(code) ? Parse(code).DisplayCode : code;

    /// <summary>不含冒号的文件名片段（冒号不能出现在 Windows 文件名里）。</summary>
    public string FileSafeKey => Kind == CryptoAssetKind.CexSpot
        ? Key
        : $"{Chain}_{Address![..6]}-{Address[^4..]}";

    internal static bool IsEvmAddress(string text) =>
        text.Length == 42
        && text.StartsWith("0x", StringComparison.Ordinal)
        && text.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0;

    internal static bool IsSolanaAddress(string text) =>
        text.Length is >= 32 and <= 44 && text.AsSpan().IndexOfAnyExcept(Base58Alphabet) < 0;
}
