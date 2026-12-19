namespace MarketAssistant.Applications.Market;

/// <summary>某个场所合约的一次已结算资金费率。</summary>
/// <param name="SettledAt">结算时间（UTC）。</param>
/// <param name="Rate">该次结算实际使用的费率（小数，非百分比）；为正时空头收取、多头支付。</param>
public sealed record SettledFunding(DateTimeOffset SettledAt, decimal Rate);

/// <summary>
/// 按时间窗口读取已结算资金费率。生产实现是 <see cref="CryptoDerivativesAggregator"/>；
/// 独立成接口只为让雷达机会战绩的评估逻辑能用替身验证“取数失败 / 窗口无数据”。
/// </summary>
public interface ISettledFundingSource
{
    /// <summary>
    /// 读取合约在 [start, end] 内已结算的资金费率。故障向外抛出且不缓存，调用方不得把它当作“没有费率”。
    /// </summary>
    /// <param name="venue">场所名，取自 <see cref="DerivativesVenues"/>（Binance、OKX 或 Hyperliquid）。历史记录里可能出现已下线的场所名。</param>
    /// <param name="contract">该场所的合约名，取自跨场所汇总里状态为 Available 的场所报价（如 BTCUSDT、BTC-USDT-SWAP、kPEPE）。</param>
    Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string venue, string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default);
}
