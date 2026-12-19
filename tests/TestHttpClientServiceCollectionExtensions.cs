using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services;
using Microsoft.Extensions.DependencyInjection;

namespace TestMarketAssistant;

/// <summary>
/// 测试用 HttpClient 注册，直接复用生产配置（含 Resilience Handler）
/// </summary>
internal static class TestHttpClientServiceCollectionExtensions
{
    public static IServiceCollection AddTestMarketDataHttpClients(this IServiceCollection services)
    {
        return services.AddNamedMarketHttpClients();
    }

    /// <summary>
    /// 注册链上代币行情服务及其 DEX 客户端。构建 Crypto 资产 / K 线 / 行情快照 / 实时行情服务的测试容器都依赖它，
    /// 须与 <see cref="AddTestMarketDataHttpClients"/>、<c>AddMemoryCache()</c> 一起使用。
    /// </summary>
    public static IServiceCollection AddTestChainTokenMarket(this IServiceCollection services)
    {
        services.AddWeb3DataProviders();
        services.AddSingleton<ChainTokenMarketService>();
        return services;
    }
}
