using System.Numerics;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using static TestMarketAssistant.DataProviders.WalletRpcStubs;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// 监控地址相关的数据源客户端：地址校验（含 TRON 的 Base58Check）、EVM 批量 JSON-RPC 的十六进制与 decimals 解析（含 TRON 端点）、
/// Solana 多账户合并、BTC 内存池净额。网络一律用假 HttpMessageHandler。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class WalletClientsTest
{
    private const string Holder = "0x1111111111111111111111111111111111111111";
    private const string TokenA = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string TokenB = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string NotAContract = "0xcccccccccccccccccccccccccccccccccccccccc";
    private const string SolanaOwner = "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM";
    private const string MintA = "DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263";
    private const string MintB = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";
    private const string TronAddress = "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE";
    private const string TronHexAddress = "0xa2726afbecbd8e936000ed684cef5e2f5cf43008";
    private const string TronUsdtContract = "0xa614f803b6fd780986a42c78ec9c7f77e6ded13c";

    [TestMethod]
    public void WalletAddress_Evm_LowercasesAndNormalizesChainAlias()
    {
        var wallet = WalletAddress.Parse("ETH", "0xAbCdEf0123456789aBcDeF0123456789AbCdEf01");

        Assert.AreEqual("ethereum", wallet.Chain);
        Assert.AreEqual("0xabcdef0123456789abcdef0123456789abcdef01", wallet.Address);
        Assert.AreEqual(wallet.Address, wallet.RpcAddress, "EVM 地址本身就是公共 RPC 要的十六进制");
    }

    [TestMethod]
    public void WalletAddress_Solana_KeepsCase()
    {
        var wallet = WalletAddress.Parse("solana", $"  {SolanaOwner}  ");

        Assert.AreEqual("solana", wallet.Chain);
        Assert.AreEqual(SolanaOwner, wallet.Address, "base58 区分大小写，不能被改写");
    }

    [TestMethod]
    [DataRow("tron")]
    [DataRow("trx")]
    [DataRow("TRX")]
    public void WalletAddress_Tron_KeepsCaseAndExposesTheHexAddressForPublicRpc(string chain)
    {
        var wallet = WalletAddress.Parse(chain, $"  {TronAddress}  ");

        Assert.AreEqual(WalletAddress.TronChain, wallet.Chain);
        Assert.AreEqual(TronAddress, wallet.Address, "base58 区分大小写，不能被改写");
        Assert.AreEqual(TronHexAddress, wallet.RpcAddress, "公共 RPC 只认 0x 十六进制：去掉 0x41 前缀与 4 字节校验位");
        Assert.AreEqual("TRON TQn9Y2…bLSE", wallet.DisplayName);
        Assert.Contains(WalletAddress.TronChain, WalletAddress.SupportedChains, "下拉框的链选项来自 SupportedChains");
    }

    [TestMethod]
    [DataRow("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", TronUsdtContract)]
    [DataRow("TEkxiTehnzSmSe2XqrBj4w32RUN966rdz8", "0x3487b63d30b5b2c87fb7ffa8bcfade38eaac1abe")]
    public void WalletAddress_Tron_DecodesTheKnownStablecoinContractsUsedByTheReader(string base58, string hex)
    {
        Assert.AreEqual(hex, WalletAddress.Parse("tron", base58).RpcAddress);
    }

    [TestMethod]
    [DataRow("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa")]
    [DataRow("3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy")]
    [DataRow("bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq")]
    [DataRow("bc1p5d7rjq7g6rdk2yhzks9smlaqtedr4dekq08ge8ztwac72sfr9rusxg3297")]
    public void WalletAddress_Bitcoin_AcceptsLegacyP2shAndSegwitFormats(string address)
    {
        var wallet = WalletAddress.Parse("btc", address);

        Assert.AreEqual(WalletAddress.BitcoinChain, wallet.Chain);
        Assert.AreEqual(address, wallet.Address);
    }

    [TestMethod]
    [DataRow("ethereum", "0x1234")]
    [DataRow("ethereum", "0xZZ00000000000000000000000000000000000000")]
    [DataRow("solana", Holder)]
    [DataRow("bitcoin", Holder)]
    [DataRow("bitcoin", "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdi")]
    [DataRow("tron", "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSF")]
    [DataRow("tron", "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLS")]
    [DataRow("tron", "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLS0")]
    [DataRow("tron", "3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy")]
    [DataRow("tron", "1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa")]
    [DataRow("tron", Holder)]
    public void WalletAddress_InvalidInput_ThrowsFriendlyException(string chain, string address)
    {
        Assert.ThrowsExactly<FriendlyException>(() => WalletAddress.Parse(chain, address));
    }

    [TestMethod]
    public async Task EvmRpcClient_ParsesNativeAndTokenBalancesWithEachTokensOwnDecimals()
    {
        var handler = new StubHttpHandler(request => EvmBatchById(request, id => id switch
        {
            0 => Hex(BigInteger.Parse("1500000000000000000")),
            1 => Hex(1_234_500_000),
            2 => Hex(6),
            3 => Hex(BigInteger.Parse("2500000000000000000")),
            4 => Hex(18),
            _ => "0x"
        }));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var balances = await client.GetBalancesAsync("ethereum", Holder, [TokenA, TokenB, NotAContract]);

        Assert.AreEqual(1.5m, balances.Native);
        Assert.AreEqual(1234.5m, balances.Tokens[TokenA], "USDT 类 6 位小数");
        Assert.AreEqual(2.5m, balances.Tokens[TokenB], "BSC 的稳定币是 18 位小数，必须逐个读取 decimals");
        Assert.DoesNotContain(NotAContract, balances.Tokens.Keys, "合约不存在（调用返回空）的代币不出现");
        Assert.HasCount(1, handler.RequestUrls);
        Assert.StartsWith("https://ethereum-rpc.publicnode.com", handler.RequestUrls[0]);

        var body = handler.RequestBodies[0];
        Assert.Contains("eth_getBalance", body);
        Assert.Contains("0x70a08231" + Holder[2..].PadLeft(64, '0'), body, "balanceOf 的参数是左补零到 32 字节的持有人地址");
        Assert.Contains("0x313ce567", body);
    }

    [TestMethod]
    public async Task EvmRpcClient_ResponseOrderDoesNotMatter_ResultsAreMatchedById()
    {
        var handler = new StubHttpHandler(request => EvmBatchById(request, id => id switch
        {
            0 => Hex(BigInteger.Parse("2000000000000000000")),
            1 => Hex(5_000_000),
            _ => Hex(6)
        }, reverse: true));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var balances = await client.GetBalancesAsync("base", Holder, [TokenA]);

        Assert.AreEqual(2m, balances.Native);
        Assert.AreEqual(5m, balances.Tokens[TokenA]);
        Assert.StartsWith("https://base-rpc.publicnode.com", handler.RequestUrls[0]);
    }

    [TestMethod]
    public async Task EvmRpcClient_Tron_PostsToTheJsonRpcPathAndScalesTrxBySixDecimals()
    {
        var handler = new StubHttpHandler(request => EvmWallet(
            request, native: 12.5m, new Dictionary<string, (decimal, int)> { [TronUsdtContract] = (1234.5m, 6) }, nativeDecimals: 6));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var balances = await client.GetBalancesAsync(WalletAddress.TronChain, TronHexAddress, [TronUsdtContract]);

        Assert.AreEqual(12.5m, balances.Native, "TRX 只有 6 位小数，按 18 位换算会读成接近 0");
        Assert.AreEqual(1234.5m, balances.Tokens[TronUsdtContract]);
        Assert.AreEqual("https://tron-rpc.publicnode.com/jsonrpc", handler.RequestUrls.Single(), "TRON 的 JSON-RPC 必须带 /jsonrpc 路径，根路径 POST 返回 405");
        Assert.Contains("0x70a08231" + TronHexAddress[2..].PadLeft(64, '0'), handler.RequestBodies.Single(), "balanceOf 的参数是左补零的 0x 十六进制地址，不是 Base58");
    }

    [TestMethod]
    public async Task EvmRpcClient_TronContractError_IsReportedWithTheChainDisplayName()
    {
        // TRON 的 JSON-RPC 对不存在的合约返回错误而不是 "0x"（实测 "Smart contract is not exist."）
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(
            """
            [{"jsonrpc":"2.0","id":0,"result":"0x0"},
             {"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"Smart contract is not exist."}},
             {"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Smart contract is not exist."}}]
            """));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => client.GetBalancesAsync(WalletAddress.TronChain, TronHexAddress, [TokenA]));

        Assert.Contains("TRON 公共 RPC", exception.Message, "链名用统一显示名，不能是小写的 tron");
        Assert.Contains("Smart contract is not exist.", exception.Message);
    }

    [TestMethod]
    public async Task EvmRpcClient_RpcError_ThrowsFriendlyExceptionWithChainName()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(
            """[{"jsonrpc":"2.0","id":0,"error":{"code":-32000,"message":"rate limited"}}]"""));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => client.GetBalancesAsync("bsc", Holder, []));

        Assert.Contains("BNB Chain", exception.Message);
        Assert.Contains("rate limited", exception.Message);
    }

    [TestMethod]
    public async Task EvmRpcClient_NullResultWithoutError_IsAnIncompleteResponseNotAZeroBalance()
    {
        // 合约不存在时 eth_call 回的是 "0x"，result 为 null 又没有 error 是残缺响应；
        // 当成 "0x" 会让原生币余额被静默读成 0
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""[{"jsonrpc":"2.0","id":0,"result":null}]"""));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => client.GetBalancesAsync("ethereum", Holder, []));

        Assert.Contains("不完整", exception.Message);
    }

    [TestMethod]
    public async Task EvmRpcClient_ContractWithHostileDecimalsOrBalance_IsSkippedWithoutFailingTheChain()
    {
        // 监控地址的自选代币可以是任意合约：decimals 过大会让换算耗尽内存，余额过大会让 decimal 溢出。
        // 它们只是"不是正常代币"，不能拖垮同一条链上其他代币与原生币的读取
        const string normalToken = "0xdddddddddddddddddddddddddddddddddddddddd";
        var handler = new StubHttpHandler(request => EvmBatchById(request, id => id switch
        {
            0 => Hex(BigInteger.Parse("1500000000000000000")),
            1 => Hex(1_000),
            2 => Hex(1_000_000_000),
            3 => Hex(BigInteger.Pow(2, 256) - 1),
            4 => Hex(18),
            5 => Hex(1_234_500_000),
            6 => Hex(6),
            _ => "0x"
        }));
        var client = new EvmRpcClient(handler.CreateFactory(_ => new Uri("https://unused.invalid/")), NullLogger<EvmRpcClient>.Instance);

        var balances = await client.GetBalancesAsync("ethereum", Holder, [TokenA, TokenB, normalToken]);

        Assert.AreEqual(1.5m, balances.Native);
        Assert.HasCount(1, balances.Tokens, "decimals 荒谬的与余额超出 decimal 范围的合约都被跳过");
        Assert.AreEqual(1234.5m, balances.Tokens[normalToken]);
    }

    [TestMethod]
    public async Task SolanaRpcClient_MergesAccountsOfTheSameMintAcrossBothTokenProgramsAndSkipsZero()
    {
        var handler = new StubHttpHandler(request => SolanaWallet(
            request, 2.5m, [(MintA, "100"), (MintA, "50.5"), (MintB, "0")], [(MintB, "3")]));
        var client = new SolanaRpcClient(handler.CreateFactory(_ => new Uri("https://api.mainnet-beta.solana.com/")), NullLogger<SolanaRpcClient>.Instance);

        var balances = await client.GetBalancesAsync(SolanaOwner);

        Assert.AreEqual(2.5m, balances.Sol);
        Assert.AreEqual(150.5m, balances.Tokens[MintA], "同一 mint 的多个账户合并");
        Assert.AreEqual(3m, balances.Tokens[MintB], "Token-2022 的账户也要读；数量为 0 的账户不计");
        Assert.HasCount(3, handler.RequestUrls, "Solana 公共 RPC 不接受批量请求，逐个请求");
    }

    [TestMethod]
    public async Task SolanaRpcClient_RpcError_ThrowsFriendlyException()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(
            """{"jsonrpc":"2.0","error":{"code":-32602,"message":"Invalid param"},"id":1}"""));
        var client = new SolanaRpcClient(handler.CreateFactory(_ => new Uri("https://api.mainnet-beta.solana.com/")), NullLogger<SolanaRpcClient>.Instance);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => client.GetBalancesAsync(SolanaOwner));

        Assert.Contains("Invalid param", exception.Message);
    }

    [TestMethod]
    public async Task BitcoinAddressClient_BalanceIncludesMempoolNet()
    {
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(
            """
            {"address":"x","chain_stats":{"funded_txo_count":2,"funded_txo_sum":150000000,"spent_txo_count":1,"spent_txo_sum":50000000,"tx_count":3},
             "mempool_stats":{"funded_txo_count":0,"funded_txo_sum":0,"spent_txo_count":1,"spent_txo_sum":10000000,"tx_count":1}}
            """));
        var client = new BitcoinAddressClient(handler.CreateFactory(_ => new Uri("https://blockstream.info/api/")), NullLogger<BitcoinAddressClient>.Instance);

        var balance = await client.GetBalanceAsync("bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq");

        Assert.AreEqual(0.9m, balance, "已确认净额 1.0 BTC，内存池里正在转出 0.1 BTC");
        Assert.EndsWith("address/bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq", handler.RequestUrls[0]);
    }
}
