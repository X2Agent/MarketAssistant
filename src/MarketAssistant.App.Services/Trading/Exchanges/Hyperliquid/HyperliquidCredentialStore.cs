using System.Text.RegularExpressions;
using CryptoExchange.Net.Web3;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Settings;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// Hyperliquid 凭证：主账户地址 + Agent 钱包私钥。
/// </summary>
/// <remarks>
/// Agent 钱包由主账户在 Hyperliquid 官网批准，只能下单 / 撤单 / 设杠杆，不能提现或转账；
/// 本应用既不要求也不保存主钱包私钥。
/// </remarks>
public sealed record HyperliquidCredential(string AccountAddress, string AgentPrivateKey);

public interface IHyperliquidCredentialStore
{
    /// <summary>读取该模式已保存的凭证；未配置返回 null。</summary>
    HyperliquidCredential? Load(TradingMode mode);

    /// <summary>校验通过后保存；校验失败抛 <see cref="FriendlyException"/>，且不会写入。</summary>
    Task SaveAsync(TradingMode mode, string accountAddress, string agentPrivateKey, CancellationToken cancellationToken = default);

    void Clear(TradingMode mode);
}

/// <summary>
/// Hyperliquid 凭证存储：单独放进系统安全存储（私钥比 API Key 敏感，不并入交易所 API Key 的凭证文件），
/// 按交易环境分区；保存时一次校验，运行期不再重复校验。
/// </summary>
public sealed partial class HyperliquidCredentialStore : IHyperliquidCredentialStore
{
    private readonly ISecureSettingsStore _secretStore;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private Dictionary<string, HyperliquidCredential>? _entries;

    public HyperliquidCredentialStore(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
        : this(
            new SecureSettingsStore(AppInfo.HyperliquidSecretsStoreName, FileSystem.AppDataDirectory),
            httpClientFactory,
            loggerFactory)
    {
    }

    internal HyperliquidCredentialStore(
        ISecureSettingsStore secretStore,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory)
    {
        _secretStore = secretStore;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    /// <summary>首次访问时一次性读入；本进程是唯一写入方，之后以内存为准，避免每次下单都解密文件。</summary>
    private Dictionary<string, HyperliquidCredential> Entries =>
        _entries ??= _secretStore.Read<Dictionary<string, HyperliquidCredential>>() ?? [];

    public HyperliquidCredential? Load(TradingMode mode) => Entries.GetValueOrDefault(PartitionOf(mode));

    public async Task SaveAsync(
        TradingMode mode,
        string accountAddress,
        string agentPrivateKey,
        CancellationToken cancellationToken = default)
    {
        var partition = PartitionOf(mode);
        accountAddress = accountAddress.Trim();

        if (!AddressPattern().IsMatch(accountAddress))
            throw new FriendlyException("主账户地址格式不正确：应为 0x 开头的 42 位十六进制地址");

        var keyMatch = PrivateKeyPattern().Match(agentPrivateKey.Trim());
        if (!keyMatch.Success)
            throw new FriendlyException("Agent 私钥格式不正确：应为 64 位十六进制（可带 0x 前缀）");

        var privateKey = "0x" + keyMatch.Groups["hex"].Value;
        var agentKey = EthKey.FromPrivateKey(privateKey);
        if (agentKey.PublicAddress.Equals(accountAddress, StringComparison.OrdinalIgnoreCase))
            throw new FriendlyException(
                "这是主钱包本身的私钥。出于安全，应用只接受 Agent 钱包私钥：请在 Hyperliquid 网页的 API 页面生成并批准一个 Agent 钱包");

        using var client = HyperliquidSdk.CreateClient(
            HyperliquidSdk.EnvironmentOf(mode),
            _httpClientFactory.CreateClient(HyperliquidSdk.HttpClientName),
            _loggerFactory);

        // 解析与验证合一：Agent 必须已被该主账户批准，否则之后每笔下单都会被交易所拒绝
        var approvedAgents = (await client.FuturesApi.Account.GetExtraAgentsAsync(accountAddress, cancellationToken)
            .ConfigureAwait(false)).Unwrap("查询 Agent 钱包");
        var approvedAgent = approvedAgents.FirstOrDefault(agent => agent.Address.Equals(agentKey.PublicAddress, StringComparison.OrdinalIgnoreCase))
            ?? throw new FriendlyException(
                $"Agent 钱包 {agentKey.PublicAddress} 尚未被主账户 {accountAddress} 批准：请先在 Hyperliquid 网页的 API 页面为它起一个名称并批准");

        // 已到期的 Agent 之后每笔下单也会被拒绝，保存时就挡住；运行中到期表现为下单被交易所明确拒绝（可见而非静默）
        if (approvedAgent.ValidUntil <= DateTime.UtcNow)
            throw new FriendlyException(
                $"Agent 钱包 {agentKey.PublicAddress} 已于 {approvedAgent.ValidUntil:yyyy-MM-dd HH:mm} (UTC) 到期：请在 Hyperliquid 网页的 API 页面重新批准一个 Agent 钱包");

        await HyperliquidSdk.EnsureTradableAccountAsync(client, accountAddress, cancellationToken).ConfigureAwait(false);

        var next = new Dictionary<string, HyperliquidCredential>(Entries)
        {
            [partition] = new(accountAddress, privateKey)
        };
        _secretStore.Write(next);
        _entries = next;
    }

    public void Clear(TradingMode mode)
    {
        var next = new Dictionary<string, HyperliquidCredential>(Entries);
        next.Remove(PartitionOf(mode));
        _secretStore.Write(next);
        _entries = next;
    }

    /// <summary>与交易数据同一套分区键；不支持的模式在这里抛错，不会静默落进别的分区。</summary>
    private static string PartitionOf(TradingMode mode) =>
        TradingEnvironmentKeys.From(new TradingEnvironment(TradingVenue.Hyperliquid, mode));

    [GeneratedRegex("^0x[0-9a-fA-F]{40}$")]
    private static partial Regex AddressPattern();

    [GeneratedRegex("^(?:0x)?(?<hex>[0-9a-fA-F]{64})$")]
    private static partial Regex PrivateKeyPattern();
}
