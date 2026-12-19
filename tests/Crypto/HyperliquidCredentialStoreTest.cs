using CryptoExchange.Net.Web3;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// Hyperliquid 凭证保存时的一次校验：格式、拒收主钱包私钥、Agent 必须已被主账户批准且未到期、账户必须是标准模式。
/// 校验失败一律不落盘；运行期不再重复校验（下单侧只在白名单与账户模式闸门里再确认一次账户模式）。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HyperliquidCredentialStoreTest
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static HyperliquidCredentialStore CreateStore(HyperliquidTestHost host, InMemorySecureSettingsStore secrets)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(host, disposeHandler: false));
        return new HyperliquidCredentialStore(secrets, factory.Object, NullLoggerFactory.Instance);
    }

    [TestMethod]
    public async Task Save_ApprovedAgentOnStandardAccount_ShouldPersistAndSurviveRestart()
    {
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();

        await CreateStore(host, secrets).SaveAsync(TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct);

        var restarted = CreateStore(host, secrets).Load(TradingMode.FuturesTestnet);
        Assert.AreEqual(new HyperliquidCredential(host.AccountAddress, host.AgentPrivateKey), restarted, "重启后（新实例读同一份安全存储）凭证仍在");
        Assert.AreEqual(
            host.AccountAddress,
            host.Single("info:extraAgents").Json.GetProperty("user").GetString(),
            "批准关系必须以主账户地址查询");
    }

    [TestMethod]
    public async Task Save_ShouldNormalizeWhitespaceAndMissingPrefix()
    {
        using var host = new HyperliquidTestHost();
        var store = CreateStore(host, new InMemorySecureSettingsStore());

        await store.SaveAsync(TradingMode.FuturesTestnet, $"  {host.AccountAddress}\n", $" {host.AgentPrivateKey[2..]} ", Ct);

        Assert.AreEqual(
            new HyperliquidCredential(host.AccountAddress, host.AgentPrivateKey),
            store.Load(TradingMode.FuturesTestnet));
    }

    [TestMethod]
    [DataRow("0x123", true, DisplayName = "地址太短")]
    [DataRow("hello", true, DisplayName = "地址不是十六进制")]
    [DataRow("", true, DisplayName = "地址为空")]
    [DataRow("agent-key-too-short", false, DisplayName = "私钥太短")]
    [DataRow("0xZZ", false, DisplayName = "私钥不是十六进制")]
    [DataRow("", false, DisplayName = "私钥为空")]
    public async Task Save_MalformedInput_ShouldFailBeforeAnyNetworkCallAndWriteNothing(string value, bool isAddress)
    {
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();
        var store = CreateStore(host, secrets);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => store.SaveAsync(
            TradingMode.FuturesTestnet,
            isAddress ? value : host.AccountAddress,
            isAddress ? host.AgentPrivateKey : value,
            Ct));

        Assert.IsEmpty(host.Calls);
        Assert.IsFalse(secrets.Exists());
    }

    [TestMethod]
    public async Task Save_MainWalletPrivateKey_ShouldBeRefusedBeforeAnyNetworkCall()
    {
        // 用户把主钱包私钥当成 Agent 私钥填进来：该私钥推出的地址就是主账户地址。应用只接受只能下单的 Agent 私钥
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();
        var store = CreateStore(host, secrets);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => store.SaveAsync(
            TradingMode.FuturesTestnet, EthKey.FromPrivateKey(host.AgentPrivateKey).PublicAddress, host.AgentPrivateKey, Ct));

        StringAssert.Contains(exception.Message, "主钱包");
        Assert.IsEmpty(host.Calls);
        Assert.IsFalse(secrets.Exists());
    }

    [TestMethod]
    public async Task Save_AgentNotApprovedByTheAccount_ShouldBeRefusedAndWriteNothing()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:extraAgents", "[]");
        var secrets = new InMemorySecureSettingsStore();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => CreateStore(host, secrets).SaveAsync(
            TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct));

        StringAssert.Contains(exception.Message, "批准");
        StringAssert.Contains(exception.Message, "名称", "匿名 Agent 查不到，提示里要告诉用户先给 Agent 起名再批准");
        Assert.IsFalse(secrets.Exists(), "没被批准的 Agent 存下去之后每笔下单都会被交易所拒绝");
    }

    [TestMethod]
    public async Task Save_AgentApprovalAlreadyExpired_ShouldBeRefusedAndWriteNothing()
    {
        using var host = new HyperliquidTestHost();
        host.On("info:extraAgents", $$"""[{"name":"agent","address":"{{host.AgentAddress.ToLowerInvariant()}}","validUntil":1600000000000}]""");
        var secrets = new InMemorySecureSettingsStore();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => CreateStore(host, secrets).SaveAsync(
            TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct));

        StringAssert.Contains(exception.Message, "到期");
        Assert.IsFalse(secrets.Exists(), "已到期的 Agent 存下去之后每笔下单都会被交易所拒绝");
    }

    [TestMethod]
    [DataRow("unifiedAccount")]
    [DataRow("portfolioMargin")]
    public async Task Save_NonStandardAccountMode_ShouldBeRefusedAndWriteNothing(string abstraction)
    {
        using var host = new HyperliquidTestHost();
        host.On("info:userAbstraction", $"\"{abstraction}\"");
        var secrets = new InMemorySecureSettingsStore();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => CreateStore(host, secrets).SaveAsync(
            TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct));

        Assert.IsFalse(secrets.Exists());
    }

    [TestMethod]
    public async Task Save_WhenTheLookupFails_ShouldPropagateInsteadOfSavingBlindly()
    {
        using var host = new HyperliquidTestHost();
        host.OnTransportFailure("info:extraAgents");
        var secrets = new InMemorySecureSettingsStore();

        await Assert.ThrowsAsync<FriendlyException>(() => CreateStore(host, secrets).SaveAsync(
            TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct));

        Assert.IsFalse(secrets.Exists());
    }

    [TestMethod]
    [DataRow(TradingMode.LiveSpot, DisplayName = "Hyperliquid 只做永续：不能把密钥存进别的分区")]
    [DataRow(TradingMode.SpotDemo)]
    public async Task Save_ForAModeWithoutAPartition_ShouldThrow(TradingMode mode)
    {
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CreateStore(host, secrets).SaveAsync(
            mode, host.AccountAddress, host.AgentPrivateKey, Ct));

        Assert.IsFalse(secrets.Exists());
    }

    [TestMethod]
    public async Task Save_ForMainnet_ShouldPersistInItsOwnPartitionAndLeaveTestnetUnconfigured()
    {
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();

        await CreateStore(host, secrets).SaveAsync(TradingMode.LiveFutures, host.AccountAddress, host.AgentPrivateKey, Ct);

        var restarted = CreateStore(host, secrets);
        Assert.AreEqual(new HyperliquidCredential(host.AccountAddress, host.AgentPrivateKey), restarted.Load(TradingMode.LiveFutures));
        Assert.IsNull(restarted.Load(TradingMode.FuturesTestnet), "主网与测试网是两个账户，存主网不能让测试网下单读到这组凭证");
    }

    [TestMethod]
    public async Task Clear_ShouldRemoveOnlyThatPartition()
    {
        using var host = new HyperliquidTestHost();
        var secrets = new InMemorySecureSettingsStore();
        var store = CreateStore(host, secrets);
        await store.SaveAsync(TradingMode.FuturesTestnet, host.AccountAddress, host.AgentPrivateKey, Ct);
        await store.SaveAsync(TradingMode.LiveFutures, host.AccountAddress, host.AgentPrivateKey, Ct);

        store.Clear(TradingMode.FuturesTestnet);

        Assert.IsNull(store.Load(TradingMode.FuturesTestnet));
        Assert.IsNull(CreateStore(host, secrets).Load(TradingMode.FuturesTestnet), "清除也要落盘");
        Assert.IsNotNull(CreateStore(host, secrets).Load(TradingMode.LiveFutures), "清除测试网凭证不能连带清掉主网的");
    }

    [TestMethod]
    public void Load_BeforeAnythingIsSaved_ShouldBeNullAndTouchNoNetwork()
    {
        using var host = new HyperliquidTestHost();

        var credential = CreateStore(host, new InMemorySecureSettingsStore()).Load(TradingMode.FuturesTestnet);

        Assert.IsNull(credential);
        Assert.IsEmpty(host.Calls);
    }
}
