using Microsoft.Extensions.DependencyInjection;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// 注册 Web3 / 链上数据客户端（DexScreener 多链 DEX 行情、GeckoTerminal 链上 K 线、GoPlus 代币安全审计、DefiLlama 协议基本面，
/// 以及监控地址的余额读取：EVM（含 TRON 的 EVM 兼容接口）/ Solana 公共 RPC 与 BTC 的 Blockstream）。
/// HttpClient 命名注册（"DexScreener" / "GeckoTerminal" / "GoPlus" / "DefiLlama" / "EvmRpc" / "SolanaRpc" / "Blockstream"）
/// 集中在宿主层 AddHttpClientsCore，本层通过 IHttpClientFactory + 现有名字消费，与 AShare 子目录模式一致。
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册 Web3 / 链上数据客户端。
    /// </summary>
    public static IServiceCollection AddWeb3DataProviders(this IServiceCollection services)
    {
        services.AddSingleton<DexScreenerClient>();
        services.AddSingleton<GeckoTerminalClient>();
        services.AddSingleton<GoPlusSecurityClient>();
        services.AddSingleton<DefiLlamaClient>();
        services.AddSingleton<EvmRpcClient>();
        services.AddSingleton<SolanaRpcClient>();
        services.AddSingleton<BitcoinAddressClient>();
        return services;
    }
}
