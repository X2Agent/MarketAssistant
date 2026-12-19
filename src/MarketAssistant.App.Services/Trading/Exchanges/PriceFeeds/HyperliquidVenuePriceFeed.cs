using System.Globalization;
using System.IO.Compression;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges.PriceFeeds;

/// <summary>
/// Hyperliquid 永续价格源：公开 WebSocket 的 <c>fastAssetCtxs</c> 频道，推送买一卖一中间价。
/// </summary>
/// <remarks>
/// <para>
/// 该频道是全市场推送，连接建立后订阅一次即可，之后只是在本地按币种过滤；首条是全量快照（给出所有币种当前的价格），
/// 之后只推有变化的币种与字段。消息体是 base64 编码、无 zlib / gzip 头的 DEFLATE 压缩 JSON。
/// 旧的 <c>allMids</c> 已被官方标注为弃用，且每条都带全量数据，带宽高一个数量级，所以不用它。
/// </para>
/// <para>
/// 价格源只读公开数据，不属于下单适配器：适配器目录有「只走 REST、不得使用 WebSocket」的资金安全护栏，
/// 行情推送因此放在本目录，不使用 SDK，也不带任何凭证。
/// </para>
/// </remarks>
internal sealed class HyperliquidVenuePriceFeed(
    TradingMode mode,
    Uri endpoint,
    ILogger<HyperliquidVenuePriceFeed> logger,
    TimeSpan? heartbeatInterval = null,
    TimeSpan? reconnectDelay = null)
    : WebSocketPriceFeed(
        new TradingEnvironment(TradingVenue.Hyperliquid, mode),
        PriceKind.Mid,
        endpoint,
        heartbeatInterval ?? TimeSpan.FromSeconds(30),
        reconnectDelay ?? TimeSpan.FromSeconds(5),
        logger)
{
    /// <summary>模式 → 公开行情主机。主网与测试网价格不同，接错会让测试单读到真实价格或反过来。</summary>
    public static Uri EndpointOf(TradingMode mode) => mode switch
    {
        TradingMode.LiveFutures => new Uri("wss://api.hyperliquid.xyz/ws"),
        TradingMode.FuturesTestnet => new Uri("wss://api.hyperliquid-testnet.xyz/ws"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Hyperliquid 只有永续：主网（LiveFutures）与测试网（FuturesTestnet）")
    };

    protected override string HeartbeatMessage => """{"method":"ping"}""";

    protected override IEnumerable<string> ConnectMessages() =>
        ["""{"method":"subscribe","subscription":{"type":"fastAssetCtxs"}}"""];

    /// <summary>BTCUSDT → BTC。不做 1000X ↔ kX 的单位换算（与下单适配器的白名单口径一致），对不上的币种就收不到价格。</summary>
    protected override string? ToWireSymbol(string instrumentSymbol) =>
        instrumentSymbol.Length > HyperliquidMarkets.QuoteAsset.Length
        && instrumentSymbol.EndsWith(HyperliquidMarkets.QuoteAsset, StringComparison.Ordinal)
            ? instrumentSymbol[..^HyperliquidMarkets.QuoteAsset.Length]
            : null;

    protected override void OnMessage(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (!root.TryGetProperty("channel", out var channel) || !root.TryGetProperty("data", out var data))
            return;

        switch (channel.GetString())
        {
            case "error":
                Logger.LogWarning("Hyperliquid 行情推送报错：{Message}", data.ToString());
                return;
            case "fastAssetCtxs" when data.GetString() is { } payload:
                PublishContexts(payload);
                return;
        }
    }

    /// <summary>解压并解析 <c>{ "BTC": { "markPx": "...", "midPx": "..." }, ... }</c>，只取被订阅币种的中间价（空盘口为 null，跳过）。</summary>
    private void PublishContexts(string payload)
    {
        using var inflater = new DeflateStream(new MemoryStream(Convert.FromBase64String(payload)), CompressionMode.Decompress);
        using var contexts = JsonDocument.Parse(inflater);
        foreach (var coin in contexts.RootElement.EnumerateObject())
        {
            if (!IsSubscribed(coin.Name)
                || !coin.Value.TryGetProperty("midPx", out var mid)
                || mid.ValueKind != JsonValueKind.String
                || !decimal.TryParse(mid.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var price))
            {
                continue;
            }

            Publish(coin.Name, price);
        }
    }
}
