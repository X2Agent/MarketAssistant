namespace MarketAssistant.Infrastructure.Core;

/// <summary>
/// 虚拟币交易对符号格式转换工具类
/// </summary>
public static class CryptoSymbolConverter
{
    /// <summary>
    /// 包装币白名单：其代码本身以 BTC/ETH/BNB 等计价货币字母结尾，
    /// 但并非交易对，须短路处理，避免被误判为“已含计价货币”。
    /// </summary>
    private static readonly HashSet<string> WrappedBaseCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "WBTC", "WETH", "STETH", "WBNB"
    };

    /// <summary>
    /// 将币种代码转换为币安交易对格式（如 BTC → BTCUSDT）
    /// </summary>
    /// <param name="symbol">币种代码，支持格式：BTC、BTCUSDT、BTC/USDT、BTC-USDT</param>
    /// <param name="quoteCurrency">计价货币，默认为 USDT</param>
    /// <returns>币安格式交易对（如 BTCUSDT）</returns>
    /// <exception cref="FriendlyException">
    /// 含 ':' 的链上代币规范键（<c>{chain}:{address}</c>）不是币安交易对，一律拒绝，
    /// 使未显式放行链上代币的路径（交易、策略、衍生品数据等）默认 fail-closed。
    /// </exception>
    public static string ToBinanceFormat(string symbol, string quoteCurrency = "USDT")
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            throw new ArgumentException("币种代码不能为空", nameof(symbol));
        }

        if (symbol.Contains(':'))
        {
            throw new FriendlyException($"该功能仅支持币安现货交易对，暂不支持链上代币：{symbol}");
        }

        symbol = symbol.Replace("crypto.", "", StringComparison.OrdinalIgnoreCase)
                       .Replace("/", "")
                       .Replace("-", "")
                       .Replace(" ", "")
                       .ToUpperInvariant();

        quoteCurrency = quoteCurrency.ToUpperInvariant();

        // 包装币（WBTC/WETH 等）本身以计价货币字母结尾，须先于后缀判断短路，避免漏加计价货币
        if (WrappedBaseCurrencies.Contains(symbol))
        {
            return $"{symbol}{quoteCurrency}";
        }

        // 如果已经包含计价货币后缀，直接返回
        var quoteCurrencies = new[] { "USDT", "BUSD", "USDC", "BTC", "ETH", "BNB", "DAI" };
        foreach (var quote in quoteCurrencies)
        {
            if (symbol.EndsWith(quote, StringComparison.Ordinal) && symbol.Length > quote.Length)
            {
                return symbol;
            }
        }

        // 添加计价货币
        return $"{symbol}{quoteCurrency}";
    }

    /// <summary>
    /// 提取基础币种名称（移除计价货币后缀）
    /// </summary>
    /// <param name="tradingPair">交易对，如 BTCUSDT</param>
    /// <returns>基础币种，如 BTC</returns>
    public static string ExtractBaseCurrency(string tradingPair)
    {
        if (string.IsNullOrWhiteSpace(tradingPair))
        {
            return string.Empty;
        }

        tradingPair = tradingPair.ToUpperInvariant();

        // 包装币（WBTC/WETH 等）本身以计价货币字母结尾，须先于后缀剥离短路，避免被截断成错误基础币
        if (WrappedBaseCurrencies.Contains(tradingPair))
        {
            return tradingPair;
        }

        // 移除常见计价货币后缀（先长后短，避免 "BTCFDUSD" 被 USD 类短后缀误截断）
        var quoteCurrencies = new[] { "USDT", "BUSD", "USDC", "FDUSD", "TUSD", "DAI", "BTC", "ETH", "BNB", "EUR", "TRY", "BRL" };
        foreach (var quote in quoteCurrencies)
        {
            if (tradingPair.EndsWith(quote, StringComparison.Ordinal) && tradingPair.Length > quote.Length)
            {
                return tradingPair.Substring(0, tradingPair.Length - quote.Length);
            }
        }

        // 如果没有匹配的后缀，返回原字符串（可能本身就是基础币种）
        return tradingPair;
    }

    /// <summary>
    /// 格式化为CoinGecko ID（用于调用CoinGecko API）
    /// </summary>
    /// <param name="symbol">币种代码，如 BTC、BTCUSDT</param>
    /// <returns>CoinGecko ID，如 bitcoin</returns>
    public static string ToCoinGeckoId(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return string.Empty;
        }

        // 标准化输入（移除前缀、转大写）
        symbol = symbol.Replace("crypto.", "", StringComparison.OrdinalIgnoreCase)
                       .Replace("/", "")
                       .Replace("-", "")
                       .Replace(" ", "")
                       .ToUpperInvariant();

        // 提取基础币种
        var baseCurrency = ExtractBaseCurrency(symbol);

        // 如果提取失败（说明没有已知后缀），使用原始symbol
        if (string.IsNullOrEmpty(baseCurrency))
        {
            baseCurrency = symbol;
        }

        baseCurrency = baseCurrency.ToLowerInvariant();

        return TryGetCoinGeckoId(baseCurrency, out var coinId) ? coinId : baseCurrency;
    }

    /// <summary>
    /// 查询内置的 symbol → CoinGecko ID 映射表。
    /// 与 <see cref="ToCoinGeckoId"/> 不同，本方法能区分"未命中"与"映射值恰好与输入相同"（如 dai → dai）。
    /// </summary>
    /// <returns>是否命中映射表</returns>
    public static bool TryGetCoinGeckoId(string baseSymbol, out string coinId)
    {
        if (string.IsNullOrWhiteSpace(baseSymbol))
        {
            coinId = string.Empty;
            return false;
        }

        if (CoinGeckoIdMapping.TryGetValue(baseSymbol.Trim().ToLowerInvariant(), out var mapped))
        {
            coinId = mapped;
            return true;
        }

        coinId = string.Empty;
        return false;
    }

    /// <summary>
    /// 常见币种的 CoinGecko ID 映射表（静态只读，避免每次调用重建）
    /// </summary>
    private static readonly Dictionary<string, string> CoinGeckoIdMapping = new(StringComparer.OrdinalIgnoreCase)
    {
        { "btc", "bitcoin" },
        { "eth", "ethereum" },
        { "bnb", "binancecoin" },
        { "xrp", "ripple" },
        { "ada", "cardano" },
        { "doge", "dogecoin" },
        { "sol", "solana" },
        { "dot", "polkadot" },
        { "matic", "matic-network" },
        { "avax", "avalanche-2" },
        { "link", "chainlink" },
        { "uni", "uniswap" },
        { "ltc", "litecoin" },
        { "etc", "ethereum-classic" },
        { "xlm", "stellar" },
        { "bch", "bitcoin-cash" },
        { "atom", "cosmos" },
        { "trx", "tron" },
        { "shib", "shiba-inu" },
        { "usdc", "usd-coin" },
        { "usdt", "tether" },
        { "dai", "dai" },
        { "busd", "binance-usd" }
    };
}
