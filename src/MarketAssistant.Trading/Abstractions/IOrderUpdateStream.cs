namespace MarketAssistant.Trading.Abstractions;

/// <summary>订单状态变化通知：订单进入终态（成交、撤销、过期、拒绝）或部分成交。</summary>
/// <param name="InstrumentSymbol">应用内部符号（如 BTCUSDT）。</param>
/// <param name="ClientOrderId">客户端订单 ID，仅用于日志关联。</param>
public sealed record OrderChange(string InstrumentSymbol, string ClientOrderId);

/// <summary>
/// 一个交易环境自己的订单状态推送流（可选能力）：有它时订单变化会立即触发对账，没有就靠周期轮询兜底。
/// 新增场所有推送能力时实现它并由 <see cref="IExchangeClientFactory.CreateOrderUpdateStream"/> 返回，监控器不用改。
/// </summary>
public interface IOrderUpdateStream
{
    /// <summary>订单进入终态或部分成交时触发（推送线程上，处理方不得阻塞）。中间态（NEW 等）由轮询覆盖，不推送。</summary>
    event Action<OrderChange>? OrderChanged;

    /// <summary>启动推送。凭证缺失等无法建立连接的情形直接跳过（不抛出），由周期轮询兜底。</summary>
    Task StartAsync();

    /// <summary>停止推送并释放连接。</summary>
    Task StopAsync();
}
