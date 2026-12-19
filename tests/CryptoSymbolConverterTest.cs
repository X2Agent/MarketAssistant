using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant;

/// <summary>
/// CryptoSymbolConverter 工具类单元测试
/// </summary>
[TestClass]
public class CryptoSymbolConverterTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_SimpleCoin_ShouldAddUSDT()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToBinanceFormat("BTC");

        // Assert
        Assert.AreEqual("BTCUSDT", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_WithCryptoPrefix_ShouldRemovePrefix()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToBinanceFormat("crypto.ETH");

        // Assert
        Assert.AreEqual("ETHUSDT", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_AlreadyHasUSDT_ShouldReturnAsIs()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToBinanceFormat("BTCUSDT");

        // Assert
        Assert.AreEqual("BTCUSDT", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_WithSlash_ShouldRemoveSlash()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToBinanceFormat("BTC/USDT");

        // Assert
        Assert.AreEqual("BTCUSDT", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_WithCustomQuote_ShouldUseCustomQuote()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToBinanceFormat("ETH", "BTC");

        // Assert
        Assert.AreEqual("ETHBTC", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ExtractBaseCurrency_FromBTCUSDT_ShouldReturnBTC()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ExtractBaseCurrency("BTCUSDT");

        // Assert
        Assert.AreEqual("BTC", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ExtractBaseCurrency_FromETHBTC_ShouldReturnETH()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ExtractBaseCurrency("ETHBTC");

        // Assert
        Assert.AreEqual("ETH", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ExtractBaseCurrency_FromBNBBUSD_ShouldReturnBNB()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ExtractBaseCurrency("BNBBUSD");

        // Assert
        Assert.AreEqual("BNB", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToCoinGeckoId_BTC_ShouldReturnBitcoin()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToCoinGeckoId("BTC");

        // Assert
        Assert.AreEqual("bitcoin", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToCoinGeckoId_BTCUSDT_ShouldReturnBitcoin()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToCoinGeckoId("BTCUSDT");

        // Assert
        Assert.AreEqual("bitcoin", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToCoinGeckoId_ETH_ShouldReturnEthereum()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToCoinGeckoId("ETH");

        // Assert
        Assert.AreEqual("ethereum", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToCoinGeckoId_UnknownCoin_ShouldReturnLowercase()
    {
        // Arrange & Act
        var result = CryptoSymbolConverter.ToCoinGeckoId("NEWCOIN");

        // Assert
        Assert.AreEqual("newcoin", result);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_EmptyString_ShouldThrowException()
    {
        // Arrange & Act & Assert
        Assert.ThrowsExactly<ArgumentException>(() => CryptoSymbolConverter.ToBinanceFormat(""));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ToBinanceFormat_NullString_ShouldThrowException()
    {
        // Arrange & Act & Assert
        Assert.ThrowsExactly<ArgumentException>(() => CryptoSymbolConverter.ToBinanceFormat(null!));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("solana:EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")]
    public void ToBinanceFormat_ChainTokenKey_ShouldFailClosed(string chainTokenKey)
    {
        // 链上代币规范键不是币安交易对：不得被拼成 ETHEREUM:0X…USDT 发给币安
        Assert.ThrowsExactly<FriendlyException>(() => CryptoSymbolConverter.ToBinanceFormat(chainTokenKey));
    }
}
