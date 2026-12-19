using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

/// <summary>
/// DexScreener 响应夹具（字段形态取自 2026-11-29 实测响应），链上代币各测试类共用。
/// </summary>
internal static class ChainTokenFixtures
{
    public const string PepeAddress = "0x6982508145454ce325ddbe47a25d4ec3d2311933";
    public const string PepeKey = "ethereum:" + PepeAddress;
    public const string PepePool = "0xa43fe16908251ee70ef74718545e4fe6c5ccec9f";
    public const string WethAddress = "0xc02aaa39b223fe8d0a0e5c4f27ead9083c756cc2";
    public const string BonkMint = "DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263";

    public static string PairJson(
        string chain, string pairAddress, string baseAddress, string baseSymbol, string quoteSymbol,
        string priceUsd, decimal liquidityUsd, decimal volume24h = 1_000_000m, string? baseName = null) =>
        FormattableString.Invariant($$"""
            {"chainId":"{{chain}}","dexId":"uniswap","url":"https://dexscreener.com/{{chain}}/{{pairAddress}}","pairAddress":"{{pairAddress}}",
             "baseToken":{"address":"{{baseAddress}}","name":"{{baseName ?? baseSymbol}}","symbol":"{{baseSymbol}}"},
             "quoteToken":{"address":"0xquote","name":"{{quoteSymbol}}","symbol":"{{quoteSymbol}}"},
             "priceUsd":"{{priceUsd}}","volume":{"h24":{{volume24h}},"h6":1,"h1":1},"priceChange":{"h24":5.5},
             "liquidity":{"usd":{{liquidityUsd}},"base":1,"quote":1},"fdv":1000000,"marketCap":900000,"pairCreatedAt":1677761811000}
            """);

    public static string PairsEnvelope(params string[] pairs) => $$"""{"schemaVersion":"1.0.0","pairs":[{{string.Join(',', pairs)}}]}""";

    /// <summary>
    /// 桩响应的链上代币行情服务（不访问真实网络）：所有请求走同一个响应函数，
    /// 缺省返回空交易对列表（没有池）；<c>token-pairs/v1</c> 接口的响应体是裸数组。
    /// </summary>
    public static ChainTokenMarketService CreateMarketService(Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
    {
        var handler = new StubHttpHandler(responder ?? (_ => StubHttpHandler.Json("[]")));
        var factory = handler.CreateFactory(_ => new Uri("https://api.dexscreener.com/"));
        return new ChainTokenMarketService(
            new DexScreenerClient(factory, NullLogger<DexScreenerClient>.Instance),
            new GeckoTerminalClient(factory, NullLogger<GeckoTerminalClient>.Instance),
            new MemoryCache(new MemoryCacheOptions()));
    }
}
