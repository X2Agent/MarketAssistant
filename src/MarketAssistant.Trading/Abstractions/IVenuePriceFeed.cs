using System.ComponentModel;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Trading.Abstractions;

/// <summary>价格源口径：各场所的「当前价」含义不同，使用方（策略触发、套利基差）据此理解数字；界面用描述文案标明。</summary>
public enum PriceKind
{
    /// <summary>最新成交价。币安的合约环境沿用现货最新价（既有行为，价差通常很小）。</summary>
    [Description("成交价")]
    Last,

    /// <summary>买一卖一中间价。</summary>
    [Description("买卖盘中间价")]
    Mid
}

/// <summary>
/// 一个交易环境自己的实时价格推送源：策略触发等需要「该场所价格」的组件只认这个接口，
/// 新增场所实现它并由 <see cref="IExchangeClientFactory.CreatePriceFeed"/> 返回即可，监控器不用改。
/// </summary>
/// <remarks>
/// 订阅模型：每个订阅方（<c>subscriberKey</c>）整体替换自己的标的集合，实际订阅为所有订阅方的并集，并集为空时断开连接。
/// 连接问题通过事件上报并在内部自动重连，<see cref="SubscribeAsync"/> 不因连接失败而抛出。
/// </remarks>
public interface IVenuePriceFeed
{
    /// <summary>本价格源所属的交易环境。</summary>
    TradingEnvironment Environment { get; }

    /// <summary>推送价格的口径。</summary>
    PriceKind PriceKind { get; }

    /// <summary>价格更新（应用内部符号如 BTCUSDT，价格）。在推送线程上触发，处理方不得阻塞。</summary>
    event Action<string, decimal>? PriceUpdated;

    /// <summary>连接中断（随后自动重连）。</summary>
    event Action? ConnectionInterrupted;

    /// <summary>断线后重新连上（首次连接不触发）。</summary>
    event Action? ConnectionRestored;

    /// <summary>以订阅方身份订阅：整体替换该订阅方的标的集合。符号为应用内部格式，不区分大小写。</summary>
    Task SubscribeAsync(string subscriberKey, IEnumerable<string> instrumentSymbols);

    /// <summary>取消该订阅方的全部订阅，不影响其他订阅方。</summary>
    Task UnsubscribeAllAsync(string subscriberKey);
}
