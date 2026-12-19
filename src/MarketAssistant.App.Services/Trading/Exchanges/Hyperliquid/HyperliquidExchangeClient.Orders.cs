using System.Globalization;
using CryptoExchange.Net.Objects.Errors;
using HyperLiquid.Net.Objects.Models;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using HlOrderSide = HyperLiquid.Net.Enums.OrderSide;
using HlOrderStatus = HyperLiquid.Net.Enums.OrderStatus;
using HlOrderType = HyperLiquid.Net.Enums.OrderType;
using HlTimeInForce = HyperLiquid.Net.Enums.TimeInForce;
using HlTpSlType = HyperLiquid.Net.Enums.TpSlType;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

internal sealed partial class HyperliquidExchangeClient
{
    /// <summary>
    /// 市价单的滑点带：与 <c>TradeExecutor</c> 限价单的默认滑点容忍一致（0.3%）。
    /// Hyperliquid 没有原生市价单，市价 = 带价格上限的 IOC 限价单；SDK 自带的市价辅助默认 5% 滑点，不用。
    /// </summary>
    private const decimal MarketOrderSlippage = 0.003m;

    /// <summary>
    /// 只减仓市价单（平仓、紧急平仓、对冲回滚）的价格带：5%，与 SDK 市价辅助的默认一致。
    /// 离场优先保证成交：0.3% 的价带在行情急动或盘口偏薄时会让 IOC 整笔不成交，而离场失败的代价远大于一次较差的成交价；
    /// 实际仍按盘口逐档成交，价带只是最差价的上限。
    /// </summary>
    private const decimal ExitOrderSlippage = 0.05m;

    /// <summary>
    /// 触发市价单的保护价带（相对触发价）。⚠ 交易所对触发市价单 p 字段的语义与触发方向，待测试网实测确认。
    /// </summary>
    private const decimal TriggerOrderPriceBand = 0.10m;

    public async Task<ExchangeOrderResult> PlaceOrderAsync(
        string instrumentSymbol, OrderSide side, OrderType type,
        decimal quantity, decimal? price = null,
        string? clientOrderId = null,
        bool reduceOnly = false,
        string? positionSide = null,
        decimal? stopPrice = null,
        int? trailingDelta = null,
        CancellationToken ct = default)
    {
        var address = Authenticate();
        var (sdkType, timeInForce, triggerKind) = MapOrderType(type);

        // 白名单与账户模式：不通过则明确拒绝（订单没有发出）。两者互不依赖，并发查询少一次往返；都不通过时先报白名单
        var resolving = markets.ResolveAsync(instrumentSymbol, reduceOnly, ct);
        var checkingAccount = HyperliquidSdk.EnsureTradableAccountAsync(client, address, ct);
        await Task.WhenAll(resolving, checkingAccount).ConfigureAwait(false);
        var market = await resolving.ConfigureAwait(false);

        var roundedQuantity = market.RoundQuantity(quantity);
        if (roundedQuantity <= 0)
            throw new FriendlyException(
                $"下单数量 {quantity} 小于 {market.Coin} 的最小数量精度（{market.QuantityDecimals} 位小数），已拒绝");

        var (orderPrice, triggerPrice) = type switch
        {
            OrderType.Market => (
                WithBand(market.ReferencePrice, side, reduceOnly ? ExitOrderSlippage : MarketOrderSlippage), default(decimal?)),
            OrderType.StopMarket or OrderType.TakeProfitMarket => TriggerOrderPrices(side, stopPrice),
            _ => (price ?? throw new FriendlyException("限价单必须提供价格"), default(decimal?))
        };

        // 先写后发：映射写不进去就不下单，否则挂单出现后会认不出是本应用的订单
        var cloid = clientOrderId is null
            ? null
            : await clientOrderIds.RememberAsync(clientOrderId, ct).ConfigureAwait(false);

        var result = await client.FuturesApi.Trading.PlaceOrderAsync(
                market.Coin,
                side == OrderSide.Buy ? HlOrderSide.Buy : HlOrderSide.Sell,
                sdkType,
                roundedQuantity,
                market.RoundPrice(orderPrice),
                timeInForce,
                reduceOnly,
                cloid,
                triggerPrice is { } trigger ? market.RoundPrice(trigger) : null,
                triggerKind,
                ct: ct)
            .ConfigureAwait(false);

        // 只做 Maker 订单会立即成交时，交易所以「订单配置被拒」应答（Alo 被拒）
        if (type == OrderType.PostOnlyLimit && result.Error?.ErrorType == ErrorType.RejectedOrderConfiguration)
            throw new PostOnlyWouldTakeException($"Hyperliquid 只做 Maker 订单会立即成交，已被交易所拒绝：{result.Error.Message}");

        var placed = result.Unwrap("下单");

        ExchangeOrderResult order;
        try
        {
            order = await QueryOrderAsync(placed.OrderId, cloid: null, ct).ConfigureAwait(false);
        }
        catch (FriendlyException exception) when (exception.InnerException is null)
        {
            // 订单已被受理：回查失败不能以「明确拒单」的形状抛出，否则执行链会把已落地的订单当作失败而重发
            throw new InvalidOperationException(
                $"Hyperliquid 已受理订单 {placed.OrderId.ToString(CultureInfo.InvariantCulture)}，但回查订单详情失败，订单状态未知：{exception.Message}",
                exception);
        }

        // 成交明细（userFills）可能略滞后于订单状态：缺明细时改用下单回执里的成交均价。
        // 否则均价会退回到 IOC 价格带的边缘（平仓最多偏 5%），污染对冲腿的成本价与已实现盈亏；手续费此时未知，按 0 入账
        if (order.ExecutedQty > 0 && order.AveragePrice == 0 && placed.AveragePrice is { } averagePrice and > 0)
        {
            order.AveragePrice = averagePrice;
            order.CumulativeQuoteQty = averagePrice * order.ExecutedQty;
        }

        return order;
    }

    /// <summary>订单类型 → SDK 动作。追踪止损与现货条件单没有对应物，明确拒绝（能力闸门）。</summary>
    private static (HlOrderType Type, HlTimeInForce? TimeInForce, HlTpSlType? TriggerKind) MapOrderType(OrderType type) => type switch
    {
        OrderType.Limit => (HlOrderType.Limit, HlTimeInForce.GoodTillCanceled, null),
        OrderType.PostOnlyLimit => (HlOrderType.Limit, HlTimeInForce.PostOnly, null),
        OrderType.Market => (HlOrderType.Limit, HlTimeInForce.ImmediateOrCancel, null),
        OrderType.StopMarket => (HlOrderType.StopMarket, null, HlTpSlType.StopLoss),
        OrderType.TakeProfitMarket => (HlOrderType.StopMarket, null, HlTpSlType.TakeProfit),
        _ => throw new FriendlyException($"Hyperliquid 不支持 {type} 订单（追踪止损与现货条件单不可用）")
    };

    private static (decimal OrderPrice, decimal? TriggerPrice) TriggerOrderPrices(OrderSide side, decimal? stopPrice)
    {
        var trigger = stopPrice ?? throw new FriendlyException("条件单必须提供触发价");
        return (WithBand(trigger, side, TriggerOrderPriceBand), trigger);
    }

    /// <summary>买单向上、卖单向下偏移，保证 IOC / 触发后的市价单能吃到对手盘。</summary>
    private static decimal WithBand(decimal reference, OrderSide side, decimal band) =>
        side == OrderSide.Buy ? reference * (1 + band) : reference * (1 - band);

    /// <summary>
    /// 状态归一为币安词汇。未识别的状态大声失败，而不是默认成「挂单中」或「已成交」——
    /// 映射漏掉的状态会让订单永远挂着或被误记成交（SDK 对未知状态字符串给出未定义枚举值）。
    /// </summary>
    internal static string MapStatus(HlOrderStatus status, decimal executedQuantity) => status switch
    {
        HlOrderStatus.Open or HlOrderStatus.WaitingFill or HlOrderStatus.WaitingTrigger or HlOrderStatus.Triggered =>
            executedQuantity > 0 ? "PARTIALLY_FILLED" : "NEW",
        HlOrderStatus.Filled => "FILLED",
        HlOrderStatus.Canceled or HlOrderStatus.MarginCanceled or HlOrderStatus.RejectedSiblingFilledCanceled
            or HlOrderStatus.OpenInterestCapCanceled or HlOrderStatus.VaultWithdrawalCanceled
            or HlOrderStatus.SelfTradeCanceled or HlOrderStatus.DelistedCanceled
            or HlOrderStatus.LiquidatedCanceled or HlOrderStatus.ScheduledCancel => "CANCELED",
        HlOrderStatus.Rejected or HlOrderStatus.RejectedInsufficientBalance or HlOrderStatus.RejectedIOC
            or HlOrderStatus.RejectedBadPrice or HlOrderStatus.RejectedInsufficientMargin
            or HlOrderStatus.RejectedMinValue or HlOrderStatus.ReduceOnlyRejected
            or HlOrderStatus.PositionIncreaseAtOpenInterestCapRejected or HlOrderStatus.PositionFlipAtOpenInterestCapRejected
            or HlOrderStatus.TooAggressiveAtOpenInterestCapRejected or HlOrderStatus.OpenInterestIncreaseRejected
            or HlOrderStatus.RejectedTick or HlOrderStatus.RejectedBadTriggerPrice
            or HlOrderStatus.RejectedNoLiquidity or HlOrderStatus.RejectedOracle
            or HlOrderStatus.RejectedPerpMaxPosition => "REJECTED",
        _ => throw new InvalidOperationException($"无法识别的 Hyperliquid 订单状态：{status}")
    };

    /// <summary>类型串让 <c>IsConditional</c> 与条件单对账能按类型匹配；未识别的类型原样给出，不吞掉交易所新增的类型。</summary>
    private static string MapType(HlOrderType type) => type switch
    {
        HlOrderType.Limit => "LIMIT",
        HlOrderType.Market => "MARKET",
        HlOrderType.StopMarket => "STOP_MARKET",
        HlOrderType.StopLimit => "STOP",
        HlOrderType.TakeProfitMarket => "TAKE_PROFIT_MARKET",
        HlOrderType.TakeProfit => "TAKE_PROFIT",
        _ => type.ToString().ToUpperInvariant()
    };

    private static ExchangeOrderResult MapOrder(
        HyperLiquidOrder order,
        string status,
        string clientOrderId,
        IReadOnlyCollection<HyperLiquidUserTrade> fills)
    {
        var filledQuantity = fills.Sum(fill => fill.Quantity);
        var filledNotional = fills.Sum(fill => fill.Price * fill.Quantity);

        return new ExchangeOrderResult
        {
            Symbol = HyperliquidMarkets.ToInstrumentSymbol(order.ExchangeSymbol),
            OrderId = order.OrderId.ToString(CultureInfo.InvariantCulture),
            ClientOrderId = clientOrderId,
            Status = status,
            Side = order.OrderSide == HlOrderSide.Buy ? "BUY" : "SELL",
            Type = MapType(order.OrderType),
            StopPrice = order.TriggerPrice ?? 0,
            RequestedQty = order.Quantity,
            ExecutedQty = order.Quantity - order.QuantityRemaining,
            Price = order.Price,
            CumulativeQuoteQty = filledNotional,
            AveragePrice = filledQuantity > 0 ? filledNotional / filledQuantity : 0,
            FillCommission = fills.Sum(fill => fill.Fee),
            // 永续以 USDC 结算，按 1:1 标注为 USDT：日统计只累计 USDT 手续费，否则会漏记
            CommissionAsset = fills.Count > 0 ? HyperliquidMarkets.QuoteAsset : null
        };
    }
}
