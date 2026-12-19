using MarketAssistant.Applications.Portfolio;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Application;

/// <summary>
/// 监控地址余额读取：EVM 只查原生币、主流稳定币与调用方给出的代币（按链过滤、同一合约不重复）；
/// Solana 取全部 SPL 代币并保持 mint 大小写；TRON 只查 TRX 与 USDT / USDC，并以 0x 十六进制地址请求；零余额不出现。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class WatchAddressBalanceReaderTest
{
    private const string EthereumUsdt = "0xdac17f958d2ee523a2206206994597c13d831ec7";
    private const string EthereumUsdc = "0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48";
    private const string Holder = "0x1111111111111111111111111111111111111111";
    private const string TronAddress = "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE";
    private const string TronHexAddress = "0xa2726afbecbd8e936000ed684cef5e2f5cf43008";
    private const string TronUsdt = "0xa614f803b6fd780986a42c78ec9c7f77e6ded13c";
    private const string TronUsdc = "0x3487b63d30b5b2c87fb7ffa8bcfade38eaac1abe";

    private static WatchAddressBalanceReader CreateReader(StubHttpHandler handler)
    {
        var factory = handler.CreateFactory(name => name == "SolanaRpc"
            ? new Uri("https://api.mainnet-beta.solana.com/")
            : new Uri("https://blockstream.info/api/"));
        return new WatchAddressBalanceReader(
            new EvmRpcClient(factory, NullLogger<EvmRpcClient>.Instance),
            new SolanaRpcClient(factory, NullLogger<SolanaRpcClient>.Instance),
            new BitcoinAddressClient(factory, NullLogger<BitcoinAddressClient>.Instance));
    }

    [TestMethod]
    public async Task ReadAsync_Evm_ReturnsNativeStablecoinsAndRequestedTokensAndSkipsZero()
    {
        var handler = new StubHttpHandler(request => WalletRpcStubs.EvmWallet(request, native: 1.25m, new Dictionary<string, (decimal, int)>
        {
            [EthereumUsdt] = (500m, 6),
            [EthereumUsdc] = (0m, 6),
            [PepeAddress] = (2_000_000m, 18)
        }));
        var reader = CreateReader(handler);

        var balances = await reader.ReadAsync(
            WalletAddress.Parse("ethereum", Holder), [CryptoAssetRef.Parse(PepeKey)]);

        var byKey = balances.ToDictionary(balance => balance.AssetKey, balance => balance.Quantity);
        Assert.AreEqual(1.25m, byKey["ETH"]);
        Assert.AreEqual(500m, byKey["USDT"], "主流稳定币用基础币种码，按币安行情估值");
        Assert.AreEqual(2_000_000m, byKey[PepeKey]);
        Assert.DoesNotContain("USDC", byKey.Keys, "零余额不出现");
        Assert.HasCount(3, byKey);
    }

    [TestMethod]
    public async Task ReadAsync_Evm_OnlyQueriesRequestedTokensOnTheAddressesChain_WithoutDuplicates()
    {
        var handler = new StubHttpHandler(request => WalletRpcStubs.EvmWallet(request, native: 0m));
        var reader = CreateReader(handler);
        CryptoAssetRef[] extraTokens =
        [
            CryptoAssetRef.Parse(PepeKey),
            CryptoAssetRef.Parse($"ethereum:{EthereumUsdt}"),
            CryptoAssetRef.Parse("bsc:0x25d887ce7a35172c62febfd67a1856f20faebb00"),
            CryptoAssetRef.Parse($"solana:{BonkMint}")
        ];

        await reader.ReadAsync(WalletAddress.Parse("ethereum", Holder), extraTokens);

        var body = handler.RequestBodies.Single();
        Assert.Contains(PepeAddress, body);
        Assert.DoesNotContain("0x25d887ce7a35172c62febfd67a1856f20faebb00", body, "其他链的代币不在这条链上查询");
        Assert.AreEqual(1, CountOccurrences(body, $"\"to\":\"{EthereumUsdt}\"", expectedPerToken: 2), "自选里重复的主流稳定币合约只查一次");
        Assert.StartsWith("https://ethereum-rpc.publicnode.com", handler.RequestUrls.Single());
    }

    [TestMethod]
    public async Task ReadAsync_Evm_FavoritedCopyOfCuratedStablecoin_IsNotCountedTwice()
    {
        var handler = new StubHttpHandler(request => WalletRpcStubs.EvmWallet(request, native: 0m, new Dictionary<string, (decimal, int)>
        {
            [EthereumUsdt] = (500m, 6)
        }));
        var reader = CreateReader(handler);

        var balances = await reader.ReadAsync(
            WalletAddress.Parse("ethereum", Holder), [CryptoAssetRef.Parse($"ethereum:{EthereumUsdt}")]);

        var usdt = balances.Single();
        Assert.AreEqual(("USDT", 500m), (usdt.AssetKey, usdt.Quantity));
    }

    [TestMethod]
    public async Task ReadAsync_Tron_QueriesWithTheHexAddressAndReturnsTrxAndUsdtSkippingZeroUsdc()
    {
        var handler = new StubHttpHandler(request => WalletRpcStubs.EvmWallet(request, native: 80m, new Dictionary<string, (decimal, int)>
        {
            [TronUsdt] = (1500.25m, 6),
            [TronUsdc] = (0m, 6)
        }, nativeDecimals: 6));
        var reader = CreateReader(handler);

        var balances = await reader.ReadAsync(WalletAddress.Parse("trx", TronAddress), [CryptoAssetRef.Parse(PepeKey)]);

        var byKey = balances.ToDictionary(balance => balance.AssetKey, balance => balance.Quantity);
        Assert.AreEqual(80m, byKey["TRX"], "TRX 由币安 TRXUSDT 估值");
        Assert.AreEqual(1500.25m, byKey["USDT"], "USDT 沿用基础币种码，会和交易所里的同名资产合并");
        Assert.HasCount(2, byKey, "零余额的 USDC 不出现");

        var body = handler.RequestBodies.Single();
        Assert.Contains(TronHexAddress, body, "公共 RPC 只认 0x 十六进制地址");
        Assert.DoesNotContain(TronAddress, body, "Base58 地址不能直接发给 RPC");
        Assert.DoesNotContain(PepeAddress, body, "自选里的 EVM 代币不在 TRON 上查询");
        Assert.AreEqual("https://tron-rpc.publicnode.com/jsonrpc", handler.RequestUrls.Single());
    }

    [TestMethod]
    public async Task ReadAsync_Solana_ReturnsSolAndAllSplTokensKeepingMintCase()
    {
        var handler = new StubHttpHandler(request => WalletRpcStubs.SolanaWallet(
            request, sol: 3m, [(BonkMint, "1000000")], [("EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", "25")]));
        var reader = CreateReader(handler);

        var balances = await reader.ReadAsync(
            WalletAddress.Parse("solana", "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM"), []);

        var byKey = balances.ToDictionary(balance => balance.AssetKey, balance => balance.Quantity);
        Assert.AreEqual(3m, byKey["SOL"]);
        Assert.AreEqual(1_000_000m, byKey[$"solana:{BonkMint}"], "mint 区分大小写，不能被改写");
        Assert.AreEqual(25m, byKey["solana:EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v"]);
    }

    [TestMethod]
    public async Task ReadAsync_Bitcoin_ReturnsBtcAndSkipsEmptyAddress()
    {
        var funded = new StubHttpHandler(_ => StubHttpHandler.Json(
            """{"chain_stats":{"funded_txo_sum":200000000,"spent_txo_sum":0},"mempool_stats":{"funded_txo_sum":0,"spent_txo_sum":0}}"""));
        var empty = new StubHttpHandler(_ => StubHttpHandler.Json(
            """{"chain_stats":{"funded_txo_sum":0,"spent_txo_sum":0},"mempool_stats":{"funded_txo_sum":0,"spent_txo_sum":0}}"""));
        var wallet = WalletAddress.Parse("bitcoin", "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq");

        var fundedBalances = await CreateReader(funded).ReadAsync(wallet, []);
        var emptyBalances = await CreateReader(empty).ReadAsync(wallet, []);

        Assert.AreEqual(("BTC", 2m), (fundedBalances.Single().AssetKey, fundedBalances.Single().Quantity));
        Assert.IsEmpty(emptyBalances);
    }

    /// <summary>合约地址在批量请求里出现的次数（每个代币两条调用）除以每个代币的调用数，得到“被查询了几次”。</summary>
    private static int CountOccurrences(string body, string fragment, int expectedPerToken) =>
        (body.Length - body.Replace(fragment, string.Empty, StringComparison.Ordinal).Length) / fragment.Length / expectedPerToken;
}
