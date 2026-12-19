namespace MarketAssistant.Applications.Arbitrage;

using MarketAssistant.DataProviders.Derivatives;

/// <summary>候选池里的一个币种及其两侧的持仓量（USD），用于排序与容量判断。</summary>
/// <param name="Symbol">基础币种符号，如 BTC、PEPE。</param>
/// <param name="SmallerOpenInterestUsd">
/// 任意两个场所组合里最大的**较小一侧**持仓量名义值，即次大持仓量：两条腿都要有深度，取较小一侧才代表真实可做的规模；
/// 场所多于两个时，薄场所不会拉低排序（它们不必是这个币的对冲腿）。
/// </param>
public sealed record ArbitrageCandidate(string Symbol, decimal SmallerOpenInterestUsd);

/// <summary>
/// 候选池构建（纯计算，无 IO）：把"哪些币值得比较"从写死的清单换成全市场。
/// </summary>
/// <remarks>
/// 规则：同一币种在 **≥2 个场所**都有合约才有跨所费率差可言，单场所不能构成两条腿。
/// 排序用**较小一侧**持仓量（任意两场所组合里最大的较小值，即次大持仓量）而不是合计——
/// 只看合计会把"一边很厚、一边很薄"的合约排上来，而薄的那一侧承受不了名义本金，等于制造出做不成的机会。
/// </remarks>
public static class ArbitrageUniverseBuilder
{
    /// <summary>默认参与比较的币种上限。</summary>
    public const int DefaultMaxCandidates = 60;

    /// <summary>
    /// 按"至少两个场所上市 + 较小一侧持仓量（次大持仓量）降序"挑出候选。
    /// </summary>
    /// <param name="venueOpenInterest">
    /// 各场所的持仓量表：场所名 → (基础币种符号 → 持仓量名义值 USD)。
    /// 调用方负责把各场所的合约名归一成基础币种符号（见 <see cref="DerivativeContractNames.ToBaseSymbol"/>）。
    /// </param>
    /// <param name="maxCandidates">上限；小于等于 0 时用 <see cref="DefaultMaxCandidates"/>。</param>
    public static IReadOnlyList<ArbitrageCandidate> Build(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> venueOpenInterest,
        int maxCandidates = DefaultMaxCandidates)
    {
        var limit = maxCandidates > 0 ? maxCandidates : DefaultMaxCandidates;

        // 币种 → 该币在各场所的持仓量
        var bySymbol = new Dictionary<string, List<decimal>>(StringComparer.OrdinalIgnoreCase);
        foreach (var venue in venueOpenInterest.Values)
        {
            foreach (var (symbol, openInterest) in venue)
            {
                if (!bySymbol.TryGetValue(symbol, out var list))
                    bySymbol[symbol] = list = [];

                list.Add(openInterest);
            }
        }

        return
        [
            .. bySymbol
                .Where(pair => pair.Value.Count >= 2)
                .Select(pair => new ArbitrageCandidate(pair.Key, pair.Value.OrderByDescending(value => value).ElementAt(1)))
                .Where(candidate => candidate.SmallerOpenInterestUsd > 0)
                .OrderByDescending(candidate => candidate.SmallerOpenInterestUsd)
                .ThenBy(candidate => candidate.Symbol, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
        ];
    }
}
