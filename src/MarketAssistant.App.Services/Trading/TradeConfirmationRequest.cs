using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 一笔需要人工批准的订单。<see cref="Environment"/> 是这笔订单实际要去的环境，
/// 批准框据此展示“真实资金 / 虚拟资金”，而不是读取当前选中的环境。
/// </summary>
public sealed record TradeConfirmationRequest(
    string Symbol,
    OrderSide Side,
    decimal Price,
    decimal Quantity,
    string Reason,
    TradingEnvironment Environment);
