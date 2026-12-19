using MarketAssistant.Agents.Tools.Models.Crypto;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// 一个永续合约场所的公开数据来源（当期费率、持仓量、已结算历史）。新增场所只需实现它并注册到 DI，
/// <see cref="CryptoDerivativesAggregator"/>、雷达扫描与候选池都不需要改动。
/// 实现不自行捕获异常：场所级隔离只在聚合器的查询边界做一次。
/// </summary>
public interface IVenueDerivativesSource
{
    /// <summary>场所名，必须取自 <see cref="DerivativesVenues"/>：它会随雷达机会战绩写进数据库，不可改名。</summary>
    string Venue { get; }

    /// <summary>雷达「数据来源」状态条里的展示名。</summary>
    string SourceName { get; }

    /// <summary>是否能一次取全市场的持仓量；只有批量场所参与候选池构建。</summary>
    bool SupportsBatchOpenInterest { get; }

    /// <summary>该币种在本场所的永续合约报价；常规命名下没有该合约返回 null（未上市）。</summary>
    Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken);

    /// <summary>全市场持仓量名义值（USD），键为基础币种符号。仅 <see cref="SupportsBatchOpenInterest"/> 为 true 时可调用。</summary>
    Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken);

    /// <summary>读取合约在 [start, end] 内已结算的资金费率；故障向外抛出，调用方不得把它当作“没有费率”。</summary>
    Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken);
}
