using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.DataProviders.Derivatives;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 对冲可执行范围：由已配置的交易环境推导出「哪些永续场所能开腿、现货腿能不能开」。
/// 雷达在理论最优对不可执行时，据此从可执行的场所里再算一个最优对（见 <see cref="ArbitrageRadarScanner"/>）；
/// 雷达本身不依赖交易模块，范围由 <see cref="IHedgeScopeProvider"/> 提供。
/// </summary>
/// <param name="PerpVenues">有可用交易环境的永续场所名（<see cref="DerivativesVenues"/> 的同一套字符串）</param>
/// <param name="SpotAvailable">币安现货腿能否开（期现套利的多头腿）</param>
public sealed record HedgeScope(IReadOnlySet<string> PerpVenues, bool SpotAvailable)
{
    public bool IsEmpty => PerpVenues.Count == 0 && !SpotAvailable;

    /// <summary>
    /// 合约是否是该场所对该币种的常规命名。千倍合约（币安 1000PEPEUSDT、Hyperliquid kPEPE）各场所的合约单位不同，
    /// 应用不做单位换算，这类机会只观察、不对冲。
    /// </summary>
    public static bool IsCanonicalContract(string symbol, string venue, string contract) =>
        string.Equals(DerivativeContractNames.ContractCandidates(symbol, venue)[0], contract, StringComparison.Ordinal);

    /// <summary>某场所的永续报价能否当对冲腿：场所有可用环境，且合约是常规命名。</summary>
    public bool Allows(string symbol, VenueDerivativesQuote quote) =>
        quote.Contract is { } contract
        && PerpVenues.Contains(quote.Venue)
        && IsCanonicalContract(symbol, quote.Venue, contract);

    internal bool Allows(FundingCandidate candidate) =>
        Allows(candidate.Symbol, candidate.IncomeLeg)
        && (candidate.PayLeg is { } payLeg ? Allows(candidate.Symbol, payLeg) : SpotAvailable);
}

/// <summary>对冲可执行范围的来源。单独成接口是为了让雷达扫描器不依赖交易模块，也便于测试替换。</summary>
public interface IHedgeScopeProvider
{
    HedgeScope Current { get; }
}
