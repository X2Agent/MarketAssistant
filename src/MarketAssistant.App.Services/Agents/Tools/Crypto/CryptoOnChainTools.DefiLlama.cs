using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Factories;
using System.ComponentModel;

namespace MarketAssistant.Agents.Tools.Crypto;

/// <summary>
/// <see cref="CryptoOnChainTools"/> 的 DefiLlama 分部：DeFi 协议基本面、公链生态指标、稳定币供应与锚定。
/// 数据免费无 Key，字段口径见 DataProviders/AGENTS.md。
/// </summary>
public sealed partial class CryptoOnChainTools
{
    /// <summary>协议解析结果：多版本协议归并为一个族，SummarySlug 是 /summary 端点使用的 slug。</summary>
    internal sealed record ProtocolFamily(string SummarySlug, IReadOnlyList<DefiLlamaProtocol> Members);

    [Description("查询 DeFi 协议的链上基本面：TVL 及涨跌、手续费、协议收入、DEX 成交量，DefiLlama 有市值时附带估值倍数（市值/TVL、市值/年化手续费）。仅适用于 DeFi 协议（如 AAVE、UNI、LDO、MKR）；BTC、ETH、SOL 等公链原生币本身不是协议，公链请改用 GetChainEconomy。")]
    public async Task<ProtocolFundamentals> GetProtocolFundamentalsAsync(
        [Description("协议名称、代币符号或 DefiLlama slug，如 Uniswap、AAVE、lido；多版本协议返回各版本合计，需要单个版本时传入版本 slug（如 uniswap-v3）")] string protocol,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("查询协议链上基本面", protocol, _logger, async _ =>
        {
            var directory = await _defiLlamaClient.GetProtocolsAsync(cancellationToken);
            var family = ResolveProtocolFamily(directory, protocol)
                ?? throw new FriendlyException($"DefiLlama 未收录协议：{protocol}。只有 DeFi 协议才有 TVL/手续费数据；公链（如 Ethereum、BNB）请改用 GetChainEconomy");

            var feesTask = _defiLlamaClient.GetProtocolSummaryAsync(DefiLlamaMetric.Fees, family.SummarySlug, cancellationToken);
            var revenueTask = _defiLlamaClient.GetProtocolSummaryAsync(DefiLlamaMetric.Revenue, family.SummarySlug, cancellationToken);
            var dexVolumeTask = _defiLlamaClient.GetProtocolSummaryAsync(DefiLlamaMetric.DexVolume, family.SummarySlug, cancellationToken);
            await Task.WhenAll(feesTask, revenueTask, dexVolumeTask);

            return BuildProtocolFundamentals(family, feesTask.Result, revenueTask.Result, dexVolumeTask.Result);
        }, cancellationToken);
    }

    [Description("查询公链生态的经济指标：链上 DeFi TVL、DEX 成交量与链上手续费（24 小时/7 日/30 日及日环比），用于判断公链的真实使用量与费用收入趋势。支持 Ethereum、Solana、BSC、Base、Arbitrum 等 DefiLlama 收录的链。")]
    public async Task<ChainEconomy> GetChainEconomyAsync(
        [Description("链名或原生代币符号，如 Ethereum、SOL、BNB、Base")] string chain,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("查询公链生态指标", chain, _logger, async _ =>
        {
            var chains = await _defiLlamaClient.GetChainsAsync(cancellationToken);
            var target = ResolveChain(chains, chain)
                ?? throw new FriendlyException($"DefiLlama 未收录链：{chain}");

            var dexVolumeTask = _defiLlamaClient.GetChainSummaryAsync(DefiLlamaMetric.DexVolume, target.Name, cancellationToken);
            var feesTask = _defiLlamaClient.GetChainSummaryAsync(DefiLlamaMetric.Fees, target.Name, cancellationToken);
            await Task.WhenAll(dexVolumeTask, feesTask);

            return BuildChainEconomy(target, dexVolumeTask.Result, feesTask.Result);
        }, cancellationToken);
    }

    [Description("查询美元稳定币的流通量变化与锚定偏离（USDT、USDC、DAI、USDe 等）。不传代号时返回流通量最大的 10 个。偏离以 bps 表示（1 bps = 0.01%），负值表示低于 1 美元；部分稳定币没有价格，此时偏离为空。流通量持续流出或明显脱锚是市场风险信号。")]
    public async Task<List<StablecoinStatus>> GetStablecoinSupplyAsync(
        [Description("稳定币代号或名称，如 USDT、USDe；留空返回流通量最大的 10 个")] string? symbol = null,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("查询稳定币供应与锚定", symbol ?? "top", _logger, async _ =>
        {
            var stablecoins = await _defiLlamaClient.GetStablecoinsAsync(cancellationToken);
            var result = SelectStablecoins(stablecoins, symbol);
            return result.Count > 0
                ? result
                : throw new FriendlyException($"DefiLlama 未收录该美元稳定币：{symbol}");
        }, cancellationToken);
    }

    /// <summary>
    /// 按名称、符号、gecko_id 或 slug 解析协议：精确 slug 只取该版本；否则按父协议归并版本，同名时取 TVL 合计最大的一族。
    /// 目录里的 CEX 储备与公链条目（category 为 CEX / Chain）不是协议，不参与模糊匹配，
    /// 否则 "BNB" 会解析成交易所资产储备或没有 TVL 的链条目；公链请走 <see cref="GetChainEconomyAsync"/>。
    /// </summary>
    internal static ProtocolFamily? ResolveProtocolFamily(IReadOnlyList<DefiLlamaProtocol> directory, string query)
    {
        var key = query.Trim();
        var exact = directory.FirstOrDefault(protocol => protocol.Slug.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return new ProtocolFamily(exact.Slug, [exact]);

        var familySlugs = directory
            .Where(protocol => protocol.Category is not ("CEX" or "Chain"))
            .Where(protocol =>
                GetFamilySlug(protocol).Equals(key, StringComparison.OrdinalIgnoreCase)
                || protocol.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol.Symbol, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol.GeckoId, key, StringComparison.OrdinalIgnoreCase))
            .Select(GetFamilySlug)
            .Distinct(StringComparer.Ordinal);

        return familySlugs
            .Select(slug => new ProtocolFamily(slug, [.. directory.Where(protocol => GetFamilySlug(protocol) == slug)]))
            .OrderByDescending(family => family.Members.Sum(member => member.Tvl ?? 0))
            .FirstOrDefault();
    }

    private static string GetFamilySlug(DefiLlamaProtocol protocol) =>
        protocol.ParentProtocol is { Length: > 0 } parent
            ? parent.Replace("parent#", string.Empty, StringComparison.Ordinal)
            : protocol.Slug;

    internal static ProtocolFundamentals BuildProtocolFundamentals(
        ProtocolFamily family,
        DefiLlamaSummary? fees,
        DefiLlamaSummary? revenue,
        DefiLlamaSummary? dexVolume)
    {
        var members = family.Members.OrderByDescending(member => member.Tvl ?? 0).ToList();
        var top = members[0];
        decimal? tvl = members.Any(member => member.Tvl.HasValue) ? members.Sum(member => member.Tvl ?? 0) : null;
        var marketCap = members.Max(member => member.Mcap);
        var notes = new List<string>();

        if (members.Count > 1)
            notes.Add($"多版本协议，TVL 为 {members.Count} 个版本合计，市值取各版本中的最大值；主要版本：{string.Join("、", members.Take(5).Select(member => member.Name))}");
        if (fees is null)
            notes.Add("DefiLlama 没有该协议的手续费数据");
        if (marketCap is null)
            notes.Add("DefiLlama 未提供该协议代币的市值，估值倍数无法计算；可用基础数据工具取得市值后自行换算（年化手续费 = 近 30 日手续费 × 365/30）");

        return new ProtocolFundamentals
        {
            Name = members.Count == 1 ? top.Name : fees?.Name ?? top.Name,
            Slug = family.SummarySlug,
            Category = top.Category,
            Symbol = members.Select(member => member.Symbol).FirstOrDefault(symbol => !string.IsNullOrEmpty(symbol)),
            Chains = [.. members.SelectMany(member => member.Chains).Distinct(StringComparer.Ordinal).Take(10)],
            TvlUsd = Round(tvl),
            TvlChange1dPercent = Round(AggregateTvlChange(members, member => member.Change1d)),
            TvlChange7dPercent = Round(AggregateTvlChange(members, member => member.Change7d)),
            Fees24hUsd = Round(fees?.Total24h),
            Fees30dUsd = Round(fees?.Total30d),
            Revenue24hUsd = Round(revenue?.Total24h),
            Revenue30dUsd = Round(revenue?.Total30d),
            DexVolume24hUsd = Round(dexVolume?.Total24h),
            DexVolume30dUsd = Round(dexVolume?.Total30d),
            MarketCapUsd = Round(marketCap),
            MarketCapToTvl = Round(Ratio(marketCap, tvl)),
            MarketCapToAnnualizedFees = Round(Ratio(marketCap, Annualize(fees?.Total30d))),
            MarketCapToAnnualizedRevenue = Round(Ratio(marketCap, Annualize(revenue?.Total30d))),
            Notes = notes
        };
    }

    /// <summary>
    /// 多版本 TVL 变化：用各版本当前 TVL 反推变化前的 TVL 再求合计变化率。
    /// TVL 归零的版本（变化 -100%）反推会除零，且对合计已无贡献，直接跳过。
    /// </summary>
    private static decimal? AggregateTvlChange(IReadOnlyList<DefiLlamaProtocol> members, Func<DefiLlamaProtocol, decimal?> changeOf)
    {
        var rows = members
            .Where(member => member.Tvl > 0 && changeOf(member) > -100)
            .Select(member => (Now: member.Tvl!.Value, Before: member.Tvl.Value / (1 + changeOf(member)!.Value / 100)))
            .ToList();
        return rows.Count == 0 ? null : (rows.Sum(row => row.Now) / rows.Sum(row => row.Before) - 1) * 100;
    }

    private static DefiLlamaChain? ResolveChain(IReadOnlyList<DefiLlamaChain> chains, string query)
    {
        var key = query.Trim();
        var canonical = ChainRegistry.Normalize(key);
        return chains.FirstOrDefault(chain => chain.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase))
            ?? chains
                .Where(chain => string.Equals(chain.TokenSymbol, key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(chain => chain.Tvl ?? 0)
                .FirstOrDefault();
    }

    internal static ChainEconomy BuildChainEconomy(DefiLlamaChain chain, DefiLlamaSummary? dexVolume, DefiLlamaSummary? fees)
    {
        var notes = new List<string>();
        if (dexVolume is null)
            notes.Add("DefiLlama 没有该链的 DEX 成交量数据");
        if (fees is null)
            notes.Add("DefiLlama 没有该链的手续费数据");

        return new ChainEconomy
        {
            Chain = chain.Name,
            TokenSymbol = chain.TokenSymbol,
            TvlUsd = Round(chain.Tvl),
            DexVolume24hUsd = Round(dexVolume?.Total24h),
            DexVolume7dUsd = Round(dexVolume?.Total7d),
            DexVolume30dUsd = Round(dexVolume?.Total30d),
            DexVolumeChange1dPercent = Round(dexVolume?.Change1d),
            Fees24hUsd = Round(fees?.Total24h),
            Fees7dUsd = Round(fees?.Total7d),
            Fees30dUsd = Round(fees?.Total30d),
            FeesChange1dPercent = Round(fees?.Change1d),
            Notes = notes
        };
    }

    /// <summary>仅美元稳定币（其余锚定资产的流通量不在 peggedUSD 字段）；不传代号取流通量最大的 10 个，指定代号最多返回 5 个同名项。</summary>
    internal static List<StablecoinStatus> SelectStablecoins(IEnumerable<DefiLlamaStablecoin> stablecoins, string? symbol)
    {
        var usdStablecoins = stablecoins.Where(coin => coin.PegType == "peggedUSD" && coin.Circulating?.PeggedUsd is not null);
        if (string.IsNullOrWhiteSpace(symbol))
            return [.. usdStablecoins.OrderByDescending(coin => coin.Circulating!.PeggedUsd).Take(10).Select(MapToStablecoinStatus)];

        var key = symbol.Trim();
        return [.. usdStablecoins
            .Where(coin => coin.Symbol.Equals(key, StringComparison.OrdinalIgnoreCase) || coin.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(coin => coin.Circulating!.PeggedUsd)
            .Take(5)
            .Select(MapToStablecoinStatus)];
    }

    private static StablecoinStatus MapToStablecoinStatus(DefiLlamaStablecoin coin)
    {
        var circulating = coin.Circulating!.PeggedUsd;
        return new StablecoinStatus
        {
            Symbol = coin.Symbol,
            Name = coin.Name,
            PegMechanism = coin.PegMechanism,
            PriceUsd = coin.Price,
            PegDeviationBps = Round((coin.Price - 1) * 10000),
            CirculatingUsd = Round(circulating),
            Change1dPercent = Round(PercentChange(circulating, coin.CirculatingPrevDay?.PeggedUsd)),
            Change7dPercent = Round(PercentChange(circulating, coin.CirculatingPrevWeek?.PeggedUsd)),
            Change30dPercent = Round(PercentChange(circulating, coin.CirculatingPrevMonth?.PeggedUsd))
        };
    }

    private static decimal? PercentChange(decimal? current, decimal? previous) =>
        current is { } now && previous is > 0 ? (now / previous.Value - 1) * 100 : null;

    private static decimal? Annualize(decimal? thirtyDayTotal) => thirtyDayTotal * 365 / 30;

    private static decimal? Ratio(decimal? numerator, decimal? denominator) =>
        numerator is { } top && denominator is > 0 ? top / denominator.Value : null;

    private static decimal? Round(decimal? value) => value.HasValue ? decimal.Round(value.Value, 2) : null;
}
