using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// <see cref="CryptoAssetRef"/> 资产身份解析与展示单元测试。
/// </summary>
[TestClass]
public class CryptoAssetRefTest
{
    private const string PepeAddressMixedCase = "0x6982508145454Ce325dDbE47a25d4ec3d2311933";
    private const string PepeAddressLower = "0x6982508145454ce325ddbe47a25d4ec3d2311933";
    private const string UsdcSolanaMint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("BTC", "BTCUSDT")]
    [DataRow("btcusdt", "BTCUSDT")]
    [DataRow("ETH/USDT", "ETHUSDT")]
    [DataRow("WBTC", "WBTCUSDT")]
    public void Parse_CexSymbol_NormalizesToBinancePair(string input, string expectedKey)
    {
        var asset = CryptoAssetRef.Parse(input);

        Assert.AreEqual(CryptoAssetKind.CexSpot, asset.Kind);
        Assert.AreEqual(expectedKey, asset.Key);
        Assert.IsNull(asset.Chain);
        Assert.IsNull(asset.Address);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Parse_EvmToken_LowercasesAddressAndNormalizesChain()
    {
        var asset = CryptoAssetRef.Parse($"ETH:{PepeAddressMixedCase}");

        Assert.AreEqual(CryptoAssetKind.ChainToken, asset.Kind);
        Assert.AreEqual($"ethereum:{PepeAddressLower}", asset.Key);
        Assert.AreEqual("ethereum", asset.Chain);
        Assert.AreEqual(PepeAddressLower, asset.Address);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Parse_SolanaToken_PreservesAddressCase()
    {
        var asset = CryptoAssetRef.Parse($"sol:{UsdcSolanaMint}");

        Assert.AreEqual($"solana:{UsdcSolanaMint}", asset.Key);
        Assert.AreEqual(UsdcSolanaMint, asset.Address);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Parse_IsIdempotentOnCanonicalKey()
    {
        var first = CryptoAssetRef.Parse($"ethereum:{PepeAddressMixedCase}");

        Assert.AreEqual(first, CryptoAssetRef.Parse(first.Key));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("zksync:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("ethereum:0x6982")]
    [DataRow("ethereum:0xZZ82508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("ethereum:6982508145454ce325ddbe47a25d4ec3d231193300")]
    [DataRow("solana:0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    [DataRow("solana:EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v0")]
    [DataRow("solana:short")]
    [DataRow("ethereum:")]
    [DataRow(":0x6982508145454ce325ddbe47a25d4ec3d2311933")]
    public void Parse_InvalidChainToken_ThrowsFriendly(string input)
    {
        Assert.ThrowsExactly<FriendlyException>(() => CryptoAssetRef.Parse(input));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void IsChainToken_DependsOnlyOnColon()
    {
        Assert.IsTrue(CryptoAssetRef.IsChainToken($"ethereum:{PepeAddressLower}"));
        Assert.IsFalse(CryptoAssetRef.IsChainToken("BTCUSDT"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void IsContractAddress_RecognizesEvmAndSolanaFormats()
    {
        Assert.IsTrue(CryptoAssetRef.IsContractAddress(PepeAddressMixedCase));
        Assert.IsTrue(CryptoAssetRef.IsContractAddress(UsdcSolanaMint));
        Assert.IsFalse(CryptoAssetRef.IsContractAddress("PEPE"));
        Assert.IsFalse(CryptoAssetRef.IsContractAddress("0x6982"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DisplayCode_UsesShortFormPerChainFamily()
    {
        Assert.AreEqual("0x6982…1933", CryptoAssetRef.Parse($"ethereum:{PepeAddressLower}").DisplayCode);
        Assert.AreEqual("EPjF…Dt1v", CryptoAssetRef.Parse($"solana:{UsdcSolanaMint}").DisplayCode);
        Assert.AreEqual("BTCUSDT", CryptoAssetRef.Parse("BTC").DisplayCode);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void FileSafeKey_ContainsNoCharactersInvalidInFileNames()
    {
        var evm = CryptoAssetRef.Parse($"ethereum:{PepeAddressLower}").FileSafeKey;
        var solana = CryptoAssetRef.Parse($"solana:{UsdcSolanaMint}").FileSafeKey;

        Assert.AreEqual("ethereum_0x6982-1933", evm);
        Assert.AreEqual("solana_EPjFWd-Dt1v", solana);
        Assert.AreEqual("BTCUSDT", CryptoAssetRef.Parse("BTC").FileSafeKey);
        foreach (var key in new[] { evm, solana })
        {
            Assert.AreEqual(-1, key.IndexOfAny(Path.GetInvalidFileNameChars()));
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ChainRegistry_MapsEveryMainstreamChainToGeckoTerminalNetwork()
    {
        var expected = new Dictionary<string, string>
        {
            ["ethereum"] = "eth",
            ["bsc"] = "bsc",
            ["polygon"] = "polygon_pos",
            ["arbitrum"] = "arbitrum",
            ["optimism"] = "optimism",
            ["avalanche"] = "avax",
            ["base"] = "base",
            ["solana"] = "solana"
        };

        CollectionAssert.AreEquivalent(expected.Keys.ToArray(), ChainRegistry.SupportedChains.ToArray());
        foreach (var (chain, network) in expected)
        {
            Assert.AreEqual(network, ChainRegistry.ToGeckoTerminalNetwork(chain));
        }
    }
}
