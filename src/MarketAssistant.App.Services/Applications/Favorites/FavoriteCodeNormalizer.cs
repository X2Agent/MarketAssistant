using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Favorites;

/// <summary>
/// 收藏（自选）代码归一化工具：所有写入/查询路径共用唯一入口，
/// 保证 SQLite 文本比较（区分大小写）下收藏状态判定一致。
/// 规则：统一大写；A股剥离 SH/SZ/BJ 交易所前缀；虚拟币保持交易对原样（大写）；
/// 链上代币（含 ':'）交给 <see cref="CryptoAssetRef"/> 规范化——地址大小写有意义，不能大写。
/// </summary>
public static class FavoriteCodeNormalizer
{
    /// <summary>
    /// 按市场归一化收藏代码（如 sh600519 → 600519、btcusdt → BTCUSDT、Ethereum:0xAbc… → ethereum:0xabc…）。
    /// </summary>
    /// <param name="code">原始资产代码（可能带交易所前缀或大小写混杂）</param>
    /// <param name="marketType">资产所属市场</param>
    /// <returns>归一化后的代码；输入为空白时返回空字符串</returns>
    public static string Normalize(string code, MarketType marketType)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        if (marketType == MarketType.Crypto && CryptoAssetRef.IsChainToken(code))
        {
            return CryptoAssetRef.Parse(code).Key;
        }

        var normalized = code.Trim().ToUpperInvariant();

        // A 股剥离交易所前缀的逻辑统一收敛到 StockSymbolConverter（沪深京一套规则），
        // 避免此处与资产服务、首页、选股页各写一份 StartsWith 简版
        if (marketType == MarketType.AShare)
        {
            return StockSymbolConverter.SplitExchangePrefix(normalized).Code;
        }

        // 虚拟币统一收敛为币安交易对格式（如 BTC → BTCUSDT、BTC/USDT → BTCUSDT），
        // 保证从选币页（基础币种）或详情页（交易对）添加自选时代码格式一致
        if (marketType == MarketType.Crypto)
        {
            return CryptoSymbolConverter.ToBinanceFormat(normalized);
        }

        return normalized;
    }
}
