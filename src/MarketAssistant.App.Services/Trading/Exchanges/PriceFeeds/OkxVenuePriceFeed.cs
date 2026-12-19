using System.Globalization;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges.PriceFeeds;

/// <summary>
/// OKX 永续价格源：公共 WebSocket 的 <c>tickers</c> 频道，推送最新成交价；每个合约一条订阅，彼此独立
/// （同一请求里混入不存在的合约只会拒绝那一个，其余照常订阅成功）。
/// </summary>
/// <remarks>
/// 模拟盘有自己的公共行情主机与自己的价格，所以实盘与模拟盘各一个实例、各连各的主机；
/// 若模拟环境读到真实价格，模拟策略的触发价就与模拟账户的成交价脱节。
/// 服务端要求空闲不超过 30 秒就发送字符串 <c>ping</c>、回 <c>pong</c>，否则会断开连接。
/// </remarks>
internal sealed class OkxVenuePriceFeed(
    TradingMode mode,
    Uri endpoint,
    ILogger<OkxVenuePriceFeed> logger,
    TimeSpan? heartbeatInterval = null,
    TimeSpan? reconnectDelay = null)
    : WebSocketPriceFeed(
        new TradingEnvironment(TradingVenue.Okx, mode),
        PriceKind.Last,
        endpoint,
        heartbeatInterval ?? TimeSpan.FromSeconds(20),
        reconnectDelay ?? TimeSpan.FromSeconds(5),
        logger)
{
    private const string QuoteAsset = "USDT";
    private const int MaxInstrumentsPerRequest = 20;

    /// <summary>模式 → 公共行情主机。8443 端口已被 OKX 宣布即将下线，统一用 443。</summary>
    public static Uri EndpointOf(TradingMode mode) => mode switch
    {
        TradingMode.LiveFutures => new Uri("wss://ws.okx.com/ws/v5/public"),
        TradingMode.FuturesTestnet => new Uri("wss://wspap.okx.com/ws/v5/public"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "OKX 只有合约：实盘（LiveFutures）与模拟盘（FuturesTestnet）")
    };

    protected override string HeartbeatMessage => "ping";

    protected override string? ToWireSymbol(string instrumentSymbol) =>
        instrumentSymbol.EndsWith(QuoteAsset, StringComparison.Ordinal)
            ? OkxAccountService.ToInstrument(instrumentSymbol)
            : null;

    protected override IEnumerable<string> SubscribeMessages(IReadOnlyCollection<string> wireSymbols) =>
        BuildRequests("subscribe", wireSymbols);

    protected override IEnumerable<string> UnsubscribeMessages(IReadOnlyCollection<string> wireSymbols) =>
        BuildRequests("unsubscribe", wireSymbols);

    protected override void OnMessage(string text)
    {
        if (text == "pong")
            return;

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.TryGetProperty("event", out var eventName))
        {
            if (eventName.GetString() == "error")
            {
                Logger.LogWarning(
                    "OKX 行情订阅被拒 {Code}：{Message}",
                    root.TryGetProperty("code", out var code) ? code.GetString() : null,
                    root.TryGetProperty("msg", out var message) ? message.GetString() : null);
            }

            return;
        }

        if (!root.TryGetProperty("data", out var ticks) || ticks.ValueKind != JsonValueKind.Array)
            return;

        foreach (var tick in ticks.EnumerateArray())
        {
            if (!tick.TryGetProperty("instId", out var instrumentId)
                || instrumentId.GetString() is not { } wireSymbol
                || !IsSubscribed(wireSymbol)
                || !tick.TryGetProperty("last", out var last)
                || !decimal.TryParse(last.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var price))
            {
                continue;
            }

            Publish(wireSymbol, price);
        }
    }

    private static IEnumerable<string> BuildRequests(string operation, IReadOnlyCollection<string> instrumentIds) =>
        instrumentIds.Chunk(MaxInstrumentsPerRequest).Select(chunk => JsonSerializer.Serialize(new
        {
            op = operation,
            args = chunk.Select(instrumentId => new { channel = "tickers", instId = instrumentId })
        }));
}
