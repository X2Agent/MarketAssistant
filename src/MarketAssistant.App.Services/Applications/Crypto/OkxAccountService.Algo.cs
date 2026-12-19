using System.Globalization;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// OKX 条件单（algo）：止损 / 止盈走 <c>/api/v5/trade/order-algo</c> 这一套独立接口，不是常规下单接口的一种 <c>ordType</c>。
/// 订单 ID 用 <c>-algoId</c>（负数）在本地与常规单区分，与币安合约 algo 单同一约定——
/// 下游（<c>ExchangeConditionOrderService</c>、<c>OrderStateSyncService</c>）按 ID 的符号走查单 / 撤单，无需知道交易所差异。
/// </summary>
public sealed partial class OkxAccountService
{
    /// <summary>
    /// 挂一条腿的条件单（止损或止盈）。一张 algo 单只带一条腿：OKX 在同一请求里同时给出两条腿时只执行止损。
    /// </summary>
    private async Task<OkxOrderResult> PlaceAlgoOrderAsync(
        string instrumentId, OrderSide side, OrderType type, decimal contracts,
        decimal? stopPrice, string? clientOrderId, bool reduceOnly, CancellationToken cancellationToken)
    {
        var body = BuildAlgoOrderBody(instrumentId, side, type, contracts, stopPrice, clientOrderId, reduceOnly);
        var response = await SendAsync<OkxOrderAck>(HttpMethod.Post, "/api/v5/trade/order-algo", body, cancellationToken);
        var ack = EnsureAccepted(response, "挂条件单");
        return new OkxOrderResult("-" + ack.AlgoId);
    }

    /// <summary>
    /// 构造条件单请求体。触发价按标记价判定（不被单笔异常成交价误触发），触发后以市价委托（<c>-1</c>）。
    /// 币安是 <c>STOP_MARKET</c> + <c>stopPrice</c>，OKX 是 <c>ordType=conditional</c> + <c>slTriggerPx</c> / <c>tpTriggerPx</c>，
    /// 两者不能共用同一份映射。<paramref name="contracts"/> 已是张数。
    /// </summary>
    internal static string BuildAlgoOrderBody(
        string instrumentId, OrderSide side, OrderType type, decimal contracts,
        decimal? stopPrice, string? clientOrderId, bool reduceOnly)
    {
        if (stopPrice is not > 0)
            throw new FriendlyException($"条件单缺少触发价: {instrumentId} {type}");

        var leg = type == OrderType.StopMarket ? "sl" : "tp";
        var body = new Dictionary<string, object>
        {
            ["instId"] = instrumentId,
            ["tdMode"] = "isolated",
            ["side"] = side == OrderSide.Buy ? "buy" : "sell",
            ["posSide"] = "net",
            ["ordType"] = "conditional",
            ["sz"] = FormatSize(contracts),
            [$"{leg}TriggerPx"] = stopPrice.Value.ToString(CultureInfo.InvariantCulture),
            [$"{leg}TriggerPxType"] = "mark",
            [$"{leg}OrdPx"] = "-1",
            // reduceOnly 的文档类型是 Boolean：发 JSON 布尔
            ["reduceOnly"] = reduceOnly
        };

        if (!string.IsNullOrEmpty(clientOrderId))
            body["algoClOrdId"] = clientOrderId;

        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// 查条件单。已触发的条件单以触发后的子订单为准（成交量、均价、手续费都在子订单上），
    /// 订单 ID 与客户 ID 仍改回 algo 的，让下游按同一个 ID 持续跟踪。
    /// </summary>
    private async Task<OkxOrderDetails> GetAlgoOrderAsync(string algoId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<OkxAlgoOrderDetails>(
            HttpMethod.Get, $"/api/v5/trade/order-algo?algoId={Uri.EscapeDataString(algoId)}", null, cancellationToken);
        EnsureSuccess(response, "查询条件单");
        var algo = response.Data.FirstOrDefault()
                   ?? throw new InvalidOperationException($"OKX 查不到条件单 {algoId}");

        if (algo.ChildOrderId.Length > 0)
        {
            var child = await GetPlainOrderAsync(algo.InstrumentId, algo.ChildOrderId, cancellationToken);
            child.OrderId = "-" + algo.AlgoId;
            child.ClientOrderId = algo.AlgoClientOrderId;
            return child;
        }

        return WithCoinQuantities(algo.ToOrderDetails(), await GetInstrumentsAsync(cancellationToken));
    }

    /// <summary>撤条件单（请求体是数组，一次最多 10 张），随后回查状态。逐单 <c>sCode</c> 非 "0" 视为撤单失败。</summary>
    private async Task<OkxOrderDetails> CancelAlgoOrderAsync(string symbol, string algoId, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new[] { new { algoId, instId = ToInstrument(symbol) } });
        var response = await SendAsync<OkxOrderAck>(HttpMethod.Post, "/api/v5/trade/cancel-algos", body, cancellationToken);
        EnsureAccepted(response, "撤条件单");

        return await GetAlgoOrderAsync(algoId, cancellationToken);
    }

    /// <summary>
    /// 当前挂着的条件单（只取 <c>conditional</c> 类型，这是本适配器唯一会挂的 algo 类型）。
    /// <paramref name="instrumentFilter"/> 是已拼好的 <c>&amp;instId=…</c> 或空串；数量仍是张数，由调用方统一换算。
    /// </summary>
    private async Task<List<OkxOrderDetails>> GetOpenAlgoOrdersAsync(string instrumentFilter, CancellationToken cancellationToken)
    {
        var response = await SendAsync<OkxAlgoOrderDetails>(
            HttpMethod.Get,
            $"/api/v5/trade/orders-algo-pending?ordType=conditional&instType=SWAP{instrumentFilter}",
            null,
            cancellationToken);
        EnsureSuccess(response, "查询条件单");
        return [.. response.Data.Select(algo => algo.ToOrderDetails())];
    }
}
