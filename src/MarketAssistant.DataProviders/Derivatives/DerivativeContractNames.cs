namespace MarketAssistant.DataProviders.Derivatives;

/// <summary>
/// 永续合约名的归一（纯字符串计算）：把各场所的合约名折成基础币种符号，
/// 让同一个币在 OKX（<c>BTC-USDT-SWAP</c>）、Binance（<c>1000PEPEUSDT</c>）、Hyperliquid（<c>kPEPE</c>）之间能对上。
/// </summary>
/// <remarks>
/// 千倍前缀（1000 / 10000 / 1000000）与 Hyperliquid 的 <c>k</c> 前缀只表示计价单位，不影响币种身份；
/// 不剥掉它们会让 PEPE 与 1000PEPE 被当成两个币，跨所比较就永远对不上。
/// Hyperliquid 的小写 <c>k</c> 前缀必须按**原大小写**判断：真实币种 KAS（Kaspa）、KAVA 本身以大写 K 开头，
/// 统一转大写后再剥前缀会把它们变成 AS / AVA。
/// </remarks>
public static class DerivativeContractNames
{
    /// <summary>OKX USDT 本位永续的合约名后缀。</summary>
    public const string OkxLinearSwapSuffix = "-USDT-SWAP";

    // 长的放前面：1000000 必须先于 1000 匹配，否则 "1000000MOG" 会被剥成 "000MOG"
    private static readonly string[] ThousandPrefixes = ["1000000", "100000", "10000", "1000"];

    /// <summary>
    /// 是否 OKX 的 USDT 本位永续。<c>instType=SWAP</c> 的批量接口还会返回币本位（<c>BTC-USD-SWAP</c>）与 USDC 本位合约，
    /// 它们的面值是美元张、持仓量口径也不同，混进来会把同一个币的持仓量取成币本位那份，本应用只交易 USDT 本位。
    /// </summary>
    public static bool IsOkxLinearSwap(string instrumentId) =>
        instrumentId.EndsWith(OkxLinearSwapSuffix, StringComparison.Ordinal);

    /// <summary>
    /// 合约名 → 基础币种符号（大写）。空输入返回 null。
    /// 例：<c>BTC-USDT-SWAP</c> → <c>BTC</c>、<c>1000PEPEUSDT</c> → <c>PEPE</c>、<c>kPEPE</c> → <c>PEPE</c>、<c>KAS</c> → <c>KAS</c>。
    /// </summary>
    public static string? ToBaseSymbol(string? contractName)
    {
        if (string.IsNullOrWhiteSpace(contractName))
            return null;

        var name = contractName.Trim();

        // OKX / Binance 的 "BASE-USDT-SWAP" 与 "BASE-USDT"（先截掉计价部分，后续大小写判断才不误伤）
        var dash = name.IndexOf('-');
        if (dash > 0)
            name = name[..dash];
        else if (name.EndsWith("USDT", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        // Hyperliquid 的千倍合约是小写 k 前缀（kPEPE），而 KAS / KAVA 这类币种是大写开头
        if (name.Length > 1 && name[0] == 'k')
            name = name[1..];

        name = name.ToUpperInvariant();

        foreach (var prefix in ThousandPrefixes)
        {
            if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal)
                && !char.IsDigit(name[prefix.Length]))
                return name[prefix.Length..];
        }

        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>
    /// 基础币种符号 → 各场所的候选合约名（按探测顺序）。
    /// OKX 不带千倍前缀，Binance 会从常规命名回退到千倍合约，Hyperliquid 会从常规名回退到 k 前缀。
    /// </summary>
    /// <param name="symbol">基础币种符号，如 PEPE。</param>
    /// <param name="venue">场所名，取自 <see cref="DerivativesVenues"/> 的同一套字符串。</param>
    public static IReadOnlyList<string> ContractCandidates(string symbol, string venue)
    {
        var upper = symbol.ToUpperInvariant();
        return venue switch
        {
            "OKX" => [$"{upper}-USDT-SWAP"],
            "Hyperliquid" => [upper, $"k{upper}"],
            _ => [$"{upper}USDT", $"1000{upper}USDT"]
        };
    }
}
