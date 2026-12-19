using MarketAssistant.Applications.Favorites;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Applications;

/// <summary>
/// <see cref="FavoriteCodeNormalizer"/> 归一化契约测试。
/// </summary>
/// <remarks>
/// 收藏状态判定完全依赖归一化口径一致（写入与查询走同一函数，SQLite 文本比较区分大小写）。
/// 交易所前缀剥离规则统一到 <see cref="MarketAssistant.Infrastructure.Core.StockSymbolConverter"/>
/// 后新增了 BJ——本测试锁定「沪深京一套规则 + 虚拟币原样」这一契约，
/// 防止某一侧回退成 StartsWith 简版导致 BJ 自选状态判失。
/// </remarks>
[TestClass]
public sealed class FavoriteCodeNormalizerTest
{
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("sh600519", "600519")]
    [DataRow("SH600519", "600519")]
    [DataRow("sz000001", "000001")]
    [DataRow("SZ000001", "000001")]
    [DataRow("bj430047", "430047")]
    [DataRow("BJ430047", "430047")]
    [DataRow("600519", "600519")]
    public void Normalize_AShare_ShouldUppercaseAndStripExchangePrefix(string input, string expected)
    {
        Assert.AreEqual(expected, FavoriteCodeNormalizer.Normalize(input, MarketType.AShare));
    }

    /// <summary>
    /// 虚拟币统一收敛为币安交易对格式（大写且补齐计价货币后缀，如 BTC → BTCUSDT）：
    /// 交易所前缀剥离规则只属于 A 股，把 "SHIBUSDT" 之类按两字符前缀剥离会毁掉标的；
    /// 同时从选币页传入基础币种（如 "BTC"）时也必须与详情页 "BTCUSDT" 归一化为同一键。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("btcusdt", "BTCUSDT")]
    [DataRow("BTCUSDT", "BTCUSDT")]
    [DataRow("shibusdt", "SHIBUSDT")]
    [DataRow("btc", "BTCUSDT")]
    [DataRow("BTC/USDT", "BTCUSDT")]
    [DataRow("wbtc", "WBTCUSDT")]
    public void Normalize_Crypto_ShouldConvertToBinanceFormat(string input, string expected)
    {
        Assert.AreEqual(expected, FavoriteCodeNormalizer.Normalize(input, MarketType.Crypto));
    }

    /// <summary>
    /// 链上代币键的地址大小写有意义：EVM 地址规范为小写，Solana 保持原样——
    /// 套用「统一大写」会把 base58 地址改成另一个（不存在的）地址。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("Ethereum:0x6982508145454Ce325dDbE47a25d4ec3d2311933", "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("eth:0x6982508145454ce325ddbe47a25d4ec3d2311933", "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("solana:DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263", "solana:DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263")]
    [DataRow("  bsc:0x25d887Ce7a35172C62FeBFD67a1856F20FaEbB00  ", "bsc:0x25d887ce7a35172c62febfd67a1856f20faebb00")]
    public void Normalize_CryptoChainToken_ShouldKeepAddressSemantics(string input, string expected)
    {
        Assert.AreEqual(expected, FavoriteCodeNormalizer.Normalize(input, MarketType.Crypto));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("pulsechain:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("ethereum:0x6982")]
    public void Normalize_CryptoChainToken_InvalidKeyThrows(string input)
    {
        Assert.ThrowsExactly<FriendlyException>(() => FavoriteCodeNormalizer.Normalize(input, MarketType.Crypto));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("")]
    [DataRow("   ")]
    public void Normalize_OnBlank_ShouldReturnEmpty(string input)
    {
        Assert.AreEqual(string.Empty, FavoriteCodeNormalizer.Normalize(input, MarketType.AShare));
        Assert.AreEqual(string.Empty, FavoriteCodeNormalizer.Normalize(input, MarketType.Crypto));
    }
}
