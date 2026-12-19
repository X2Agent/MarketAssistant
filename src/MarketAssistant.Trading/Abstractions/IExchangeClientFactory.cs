using MarketAssistant.Trading.Models;

namespace MarketAssistant.Trading.Abstractions;

/// <summary>
/// 交易所客户端工厂：按交易环境（场所 × 模式）构建对应的交易所客户端实例，
/// 使组合根与路由层不依赖具体交易所实现（P1-5）。
/// </summary>
/// <remarks>
/// <b>为什么工厂带 <see cref="Venue"/> 与 <see cref="SupportedModes"/>：</b>
/// 原先只有 <c>Create(TradingMode)</c> 时，组合根用
/// <c>Enum.GetValues&lt;TradingMode&gt;().ToDictionary(mode =&gt; mode, factory.Create)</c> 一次性建出全部客户端，
/// 这要求**单个**工厂支持枚举的每个值。加入 OKX 后，币安工厂做不出 OKX 客户端，
/// 因此改为「每个场所一个工厂，各自声明支持哪些模式」，由组合根汇总成完整的环境字典。
/// </remarks>
public interface IExchangeClientFactory
{
    /// <summary>本工厂负责的交易场所。</summary>
    TradingVenue Venue { get; }

    /// <summary>本工厂支持的模式（组合的合法性见 <see cref="TradingEnvironmentKeys.IsSupported"/> 的同名判定）。</summary>
    IReadOnlyCollection<TradingMode> SupportedModes { get; }

    /// <summary>构建指定交易模式的交易所客户端。返回的实例由调用方持有生命周期。</summary>
    /// <exception cref="ArgumentOutOfRangeException">本场所不支持该模式。</exception>
    IExchangeClient Create(TradingMode tradingMode);

    /// <summary>
    /// 构建指定交易模式的价格推送源（只读公开行情，不带凭证）。返回的实例由工厂持有，工厂释放时一并释放。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">本场所不支持该模式。</exception>
    IVenuePriceFeed CreatePriceFeed(TradingMode tradingMode);

    /// <summary>
    /// 该模式是否已配置凭证。各场所的凭证存放位置不同（币安与 OKX 共用 API Key 存储，Hyperliquid 是单独的 Agent 钱包），
    /// 只有工厂知道去哪里查，运行时据此决定哪些环境可以启用自动交易。
    /// </summary>
    bool IsConfigured(TradingMode tradingMode);

    /// <summary>
    /// 构建指定交易模式的订单状态推送流；该场所/模式没有推送能力时返回 null（靠周期轮询对账）。
    /// 返回的实例由调用方持有生命周期。
    /// </summary>
    IOrderUpdateStream? CreateOrderUpdateStream(TradingMode tradingMode) => null;
}
