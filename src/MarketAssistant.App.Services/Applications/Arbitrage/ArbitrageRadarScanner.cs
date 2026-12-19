using System.Collections.Concurrent;
using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 套利雷达的一次扫描：读取公开行情，产出资金费类机会、CEX-DEX 价差与稳定币锚定状态。
/// 每个数据来源互相隔离——某个来源故障只在快照里把它标成不可用，其余来源照常出结果；
/// 取消照常向上传播。机会只做观察与成本分解，不下单。
/// </summary>
public sealed class ArbitrageRadarScanner(
    AlertRuleSymbolResolver symbolResolver,
    CryptoDerivativesAggregator derivativesAggregator,
    BinanceMarketDataService binanceService,
    DexScreenerClient dexScreenerClient,
    GoPlusSecurityClient goPlusClient,
    DefiLlamaClient defiLlamaClient,
    IMemoryCache memoryCache,
    IHedgeScopeProvider hedgeScope,
    ILogger<ArbitrageRadarScanner> logger) : IArbitrageRadarScanner
{
    private const string BinanceSpotSource = "Binance 现货";
    private const string DexScreenerSource = "DexScreener";
    private const string GoPlusSource = "GoPlus";
    private const string DefiLlamaSource = "DefiLlama";
    private const string QuoteAsset = "USDT";

    // 永续场所的来源名由已注册的场所来源给出：新增场所不需要改这里
    private IEnumerable<string> SourceNames =>
        derivativesAggregator.Sources.Select(source => source.SourceName)
            .Concat([BinanceSpotSource, DexScreenerSource, GoPlusSource, DefiLlamaSource]);

    // 自选币种之外始终覆盖的币种：既有主流币，也有在 DEX 上有主池的代币，保证没有自选时雷达也有内容
    private static readonly string[] DefaultSymbols = ["BTC", "ETH", "SOL", "BNB", "XRP", "DOGE", "LINK", "AVAX", "ARB", "PEPE"];

    // 币安现货上有 USDT 交易对的主流稳定币；只在这份名单里取交易所报价，避免同名的非稳定币资产混入
    private static readonly string[] StablecoinVenueSymbols = ["USDC", "FDUSD", "USDe", "USD1", "USDS", "RLUSD", "TUSD", "USDP", "DAI", "PYUSD"];

    // 自选之外由候选池决定；上限放宽到能覆盖全市场主流合约（候选池默认 60，这里留出余量）
    private const int MaxSymbols = 200;
    private const int MaxHistoryLookups = 8;
    private const int MaxExecutableAlternatives = 10;
    private const int Parallelism = 4;
    private const decimal MaxTokenTaxPercent = 3m;

    private static readonly TimeSpan AuditCacheDuration = TimeSpan.FromHours(6);

    public async Task<RadarSnapshot> ScanAsync(ArbitrageRadarSetting settings, CancellationToken cancellationToken = default)
    {
        var failures = new ConcurrentDictionary<string, string>();

        var favorites = await symbolResolver.ResolveWatchlistSymbolsAsync(MarketType.Crypto, cancellationToken);
        var favoriteSymbols = favorites
            .Select(code => CryptoSymbolConverter.ExtractBaseCurrency(CryptoSymbolConverter.ToBinanceFormat(code)))
            .ToList();
        var symbols = await BuildUniverseAsync(favoriteSymbols, cancellationToken);

        var stablecoinsTask = TryAsync(DefiLlamaSource, failures, () => defiLlamaClient.GetStablecoinsAsync(cancellationToken));
        var spotPrices = await TryAsync(BinanceSpotSource, failures, () => GetSpotPricesAsync(symbols, cancellationToken))
            ?? new Dictionary<string, decimal>();

        var derivatives = new ConcurrentBag<CrossVenueDerivatives>();
        await Parallel.ForEachAsync(
            symbols,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (symbol, token) => derivatives.Add(await derivativesAggregator.GetAsync(symbol, token)));
        RecordVenueFailures(derivatives, symbols.Count, failures);

        // 前 MaxHistoryLookups 条才会去查已结算历史，所以先按「每单位本金的毛收益」排：
        // 期现与跨所同样的资金占用撑起的永续名义不同，直接按单腿名义的毛年化排会偏袒期现
        var candidates = derivatives
            .SelectMany(item => FundingCandidateFinder.Find(item, SpotPriceOf(spotPrices, item.Symbol)))
            .OrderByDescending(candidate => candidate.GrossAnnualizedPercent * ArbitrageCostModel.NotionalPerCapital(candidate.Kind, settings.Leverage))
            .ToList();
        var fundingOpportunities = await Task.WhenAll(candidates.Select((candidate, index) =>
            BuildFundingOpportunityAsync(candidate, index < MaxHistoryLookups, settings, failures, cancellationToken)));
        var executableAlternatives = await BuildExecutableAlternativesAsync(
            derivatives, candidates, spotPrices, settings, failures, cancellationToken);

        var cexDexOpportunities = await ScanCexDexAsync(symbols, spotPrices, settings, failures, cancellationToken);

        var venuePrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in StablecoinVenueSymbols)
        {
            if (spotPrices.TryGetValue(symbol.ToUpperInvariant() + QuoteAsset, out var price))
                venuePrices[symbol] = price;
        }

        var stablecoins = await stablecoinsTask ?? [];

        return new RadarSnapshot
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Symbols = symbols,
            Opportunities = [.. fundingOpportunities.Concat(cexDexOpportunities)
                .OrderBy(item => item.Verdict?.Level ?? ArbitrageVerdictLevel.Watchable)
                .ThenByDescending(item => item.Analysis.CapitalNetBps)],
            ExecutableAlternatives = executableAlternatives,
            Stablecoins = StablecoinDepegDetector.Evaluate(stablecoins, venuePrices, settings.DepegThresholdPercent),
            Sources = [.. SourceNames.Select(name => new RadarSourceStatus(name, failures.TryGetValue(name, out var error) ? error : null))]
        };
    }

    /// <summary>
    /// 本次参与比较的币种：自选（用户的关注优先）+ 按持仓量挑出的全市场候选。
    /// 候选池由支持批量持仓量的场所各自的持仓量表汇总得到（见 <see cref="ArbitrageUniverseBuilder"/>），
    /// 因此覆盖范围从原来写死的 10 个币扩到几十个，且不再需要维护一份硬编码清单。
    /// </summary>
    /// <remarks>
    /// 没有候选池（批量场所取不到持仓量，或没有两个场所都有的合约）时只剩自选与默认主流币，而不是空跑一轮——
    /// 没有候选池就没有跨所费率差，但现货 + 永续与 CEX-DEX 仍需要币种清单才能工作。
    /// 场所取不到持仓量由聚合器逐场所隔离并记日志，不在这里再包一层；当前各批量场所的逐币种请求与批量接口同源，
    /// 同样会失败，并由 <see cref="RecordVenueFailures"/> 体现在来源状态上。
    /// </remarks>
    private async Task<List<string>> BuildUniverseAsync(
        IReadOnlyList<string> favoriteSymbols,
        CancellationToken cancellationToken)
    {
        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(IEnumerable<string> candidates)
        {
            foreach (var symbol in candidates)
            {
                if (seen.Add(symbol))
                    symbols.Add(symbol);
            }
        }

        // 自选币始终参与，且排在最前面（覆盖上限优先保证用户的关注对象）
        Add(favoriteSymbols);

        var venueOpenInterest = await derivativesAggregator.GetVenueOpenInterestAsync(cancellationToken);
        // 候选池上限是纯性能旋钮，不提供用户设置：固定取默认值，避免为扫描速度暴露无意义的调节项
        Add(ArbitrageUniverseBuilder.Build(venueOpenInterest, ArbitrageUniverseBuilder.DefaultMaxCandidates).Select(candidate => candidate.Symbol));

        // 主流币始终参与：候选池可能因某个场所暂时不可用而缩小，
        // 那不该让 BTC / ETH 这类必看标的悄悄从覆盖范围里消失。
        Add(DefaultSymbols);

        return [.. symbols.Take(MaxSymbols)];
    }

    /// <summary>
    /// 数据来源的隔离边界：故障记入 failures（同一来源只保留首个原因）并返回 null，取消照常向上传播。
    /// </summary>
    private async Task<T?> TryAsync<T>(string source, ConcurrentDictionary<string, string> failures, Func<Task<T>> work)
        where T : class?
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "套利雷达数据来源失败: {Source}", source);
            // 取首行：币安地区受限的提示带多行建议文案，页面只需要原因
            failures.TryAdd(source, ex.Message.Split('\n')[0]);
            return null;
        }
    }

    /// <summary>
    /// 币安现货价：币种与稳定币交易对合并成一次批量请求。批量接口遇到任何一个无效交易对都会整批 400，
    /// 所以先用交易所信息过滤成当前可交易的交易对。
    /// </summary>
    private async Task<Dictionary<string, decimal>> GetSpotPricesAsync(IEnumerable<string> symbols, CancellationToken cancellationToken)
    {
        var exchangeInfo = (await binanceService.GetExchangeInfoAsync(cancellationToken))!;
        var tradable = exchangeInfo.Symbols!.Select(item => item.Symbol).ToHashSet(StringComparer.Ordinal);

        var requested = symbols.Concat(StablecoinVenueSymbols)
            .Select(symbol => symbol.ToUpperInvariant() + QuoteAsset)
            .Where(tradable.Contains)
            .Distinct()
            .ToList();

        var tickers = await binanceService.Get24hrTickersAsync(requested, cancellationToken);
        return tickers
            .Where(ticker => ticker.LastPrice > 0)
            .ToDictionary(ticker => ticker.Symbol, ticker => ticker.LastPrice, StringComparer.Ordinal);
    }

    private static decimal? SpotPriceOf(Dictionary<string, decimal> spotPrices, string symbol) =>
        spotPrices.TryGetValue(symbol.ToUpperInvariant() + QuoteAsset, out var price) ? price : null;

    /// <summary>
    /// 把各币种里的失败场所汇总成场所级的不可用标记。聚合器已按场所隔离，这里只负责让失败在页面上可见。
    /// </summary>
    private void RecordVenueFailures(IEnumerable<CrossVenueDerivatives> derivatives, int symbolCount, ConcurrentDictionary<string, string> failures)
    {
        foreach (var venue in derivatives.SelectMany(item => item.Venues).Where(quote => quote.Status == VenueDataStatus.Failed).GroupBy(quote => quote.Venue))
        {
            failures.TryAdd(VenueSourceName(venue.Key), $"{venue.Count()}/{symbolCount} 个币种请求失败：{venue.First().Error}");
        }
    }

    private string VenueSourceName(string venue) => derivativesAggregator.Sources.First(source => source.Venue == venue).SourceName;

    private async Task<ArbitrageOpportunity> BuildFundingOpportunityAsync(
        FundingCandidate candidate,
        bool withHistory,
        ArbitrageRadarSetting settings,
        ConcurrentDictionary<string, string> failures,
        CancellationToken cancellationToken)
    {
        FundingHistorySummary? incomeHistory = null;
        FundingHistorySummary? payHistory = null;
        if (withHistory)
        {
            var incomeTask = TryAsync(VenueSourceName(candidate.IncomeLeg.Venue), failures,
                () => derivativesAggregator.GetFundingHistoryAsync(candidate.IncomeLeg, cancellationToken));
            var payTask = candidate.PayLeg is { } payLeg
                ? TryAsync(VenueSourceName(payLeg.Venue), failures, () => derivativesAggregator.GetFundingHistoryAsync(payLeg, cancellationToken))
                : Task.FromResult<FundingHistorySummary?>(null);
            incomeHistory = await incomeTask;
            payHistory = await payTask;
        }

        var (firstLegFee, secondLegFee) = candidate.Kind == ArbitrageKind.SpotPerpCarry
            ? (settings.SpotTakerFeeBps, settings.PerpTakerFeeBps)
            : (settings.PerpTakerFeeBps, settings.PerpTakerFeeBps);

        var analysis = ArbitrageCostModel.AnalyzeFundingCarry(new FundingCarryInput(
            candidate.Kind,
            candidate.GrossAnnualizedPercent,
            firstLegFee,
            secondLegFee,
            settings.CapitalUsd,
            settings.Leverage,
            candidate.SmallerOpenInterestUsd,
            incomeHistory,
            payHistory,
            candidate.BasisPercent,
            candidate.EntrySpreadBps));

        return new ArbitrageOpportunity
        {
            Kind = candidate.Kind,
            Symbol = candidate.Symbol,
            Structure = candidate.Structure,
            Summary = candidate.Summary,
            Sources = candidate.Sources,
            IncomeLeg = new OpportunityLeg(candidate.IncomeLeg.Venue, candidate.IncomeLeg.Contract!),
            PayLeg = candidate.PayLeg is { } pay ? new OpportunityLeg(pay.Venue, pay.Contract!) : null,
            Analysis = analysis,
            Verdict = ArbitrageVerdictEvaluator.Evaluate(candidate.Kind, analysis, incomeHistory, payHistory)
        };
    }

    /// <summary>
    /// 可执行替代：理论最优对里有腿落在没有配置交易环境的场所（或是千倍合约）时，只保留可执行的场所，
    /// 用同一套候选与成本模型再算一个最优对，让用户在已配置的场所里也有可开的对冲。
    /// 替代只做展示：不进告警与战绩，也不查已结算流水（结论档位因此偏保守），只保留扣费后为正的前几条。
    /// </summary>
    private async Task<IReadOnlyList<ArbitrageOpportunity>> BuildExecutableAlternativesAsync(
        IEnumerable<CrossVenueDerivatives> derivatives,
        IReadOnlyList<FundingCandidate> candidates,
        Dictionary<string, decimal> spotPrices,
        ArbitrageRadarSetting settings,
        ConcurrentDictionary<string, string> failures,
        CancellationToken cancellationToken)
    {
        var scope = hedgeScope.Current;
        if (scope.IsEmpty)
            return [];

        var theoretical = candidates.ToLookup(candidate => candidate.Symbol);
        var alternatives = derivatives.SelectMany(item =>
        {
            // 同一结构里理论最优已经可执行就不需要替代
            var executableKinds = theoretical[item.Symbol]
                .Where(candidate => scope.Allows(candidate))
                .Select(candidate => candidate.Kind)
                .ToHashSet();
            var allowed = new CrossVenueDerivatives
            {
                Symbol = item.Symbol,
                Venues = [.. item.Venues.Where(quote => scope.Allows(item.Symbol, quote))]
            };
            return FundingCandidateFinder
                .Find(allowed, scope.SpotAvailable ? SpotPriceOf(spotPrices, item.Symbol) : null)
                .Where(candidate => !executableKinds.Contains(candidate.Kind));
        }).ToList();

        var built = await Task.WhenAll(alternatives.Select(candidate =>
            BuildFundingOpportunityAsync(candidate, false, settings, failures, cancellationToken)));
        return [.. built
            .Where(item => item.IsNetPositive)
            .OrderByDescending(item => item.Analysis.CapitalNetAnnualizedPercent ?? 0m)
            .Take(MaxExecutableAlternatives)];
    }

    /// <summary>
    /// CEX-DEX 价差：只看有币安现货价的币种，在 DexScreener 里挑出可比较的主池，
    /// 再用 GoPlus 过滤蜜罐、高危与高税代币。挑不出主池或审计不通过的币种不产生机会。
    /// </summary>
    private async Task<List<ArbitrageOpportunity>> ScanCexDexAsync(
        IEnumerable<string> symbols,
        Dictionary<string, decimal> spotPrices,
        ArbitrageRadarSetting settings,
        ConcurrentDictionary<string, string> failures,
        CancellationToken cancellationToken)
    {
        var opportunities = new ConcurrentBag<ArbitrageOpportunity>();
        var priced = symbols
            .Select(symbol => (Symbol: symbol, CexPrice: SpotPriceOf(spotPrices, symbol)))
            .Where(item => item.CexPrice is not null);

        await Parallel.ForEachAsync(
            priced,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (item, token) =>
            {
                // 来源已经故障时本轮不再逐个币种重试，避免对不可用的服务连续发请求
                if (failures.ContainsKey(DexScreenerSource) || failures.ContainsKey(GoPlusSource))
                    return;

                var cexPrice = item.CexPrice!.Value;
                var pairs = await TryAsync(DexScreenerSource, failures, () => dexScreenerClient.SearchPairsAsync(item.Symbol, token));
                var pool = pairs is null ? null : DexMainPoolSelector.Select(item.Symbol, cexPrice, pairs);
                if (pool is null || !IsAuditable(pool.Pair.ChainId))
                    return;

                var audit = await TryAsync(GoPlusSource, failures, () => GetTokenAuditAsync(pool.Pair.ChainId, pool.Pair.BaseToken.Address, token));
                if (audit is null || audit.RiskLevel == "danger"
                    || Math.Max(audit.BuyTaxPercent ?? 0, audit.SellTaxPercent ?? 0) > MaxTokenTaxPercent)
                    return;

                opportunities.Add(BuildCexDexOpportunity(item.Symbol, cexPrice, pool, audit, settings));
            });

        return [.. opportunities];
    }

    private static ArbitrageOpportunity BuildCexDexOpportunity(
        string symbol, decimal cexPrice, DexMainPool pool, TokenSecurityReport audit, ArbitrageRadarSetting settings)
    {
        var chain = pool.Pair.ChainId;
        var buyOnCex = pool.PriceUsd > cexPrice;

        return new ArbitrageOpportunity
        {
            Kind = ArbitrageKind.CexDexSpread,
            Symbol = symbol,
            Structure = buyOnCex ? $"买 Binance / 卖 {chain} DEX" : $"买 {chain} DEX / 卖 Binance",
            Summary = $"Binance 现货 ${cexPrice:0.########} vs {pool.Pair.DexId}（{chain}）主池 ${pool.PriceUsd:0.########}，" +
                      $"池流动性 ${pool.LiquidityUsd:N0}，24 小时成交 ${pool.Pair.Volume?.H24:N0}",
            Sources = [BinanceSpotSource, DexScreenerSource, GoPlusSource],
            Analysis = ArbitrageCostModel.AnalyzeCexDex(new CexDexInput(
                cexPrice,
                pool.PriceUsd,
                chain,
                settings.SpotTakerFeeBps,
                (audit.BuyTaxPercent ?? 0) * 100,
                (audit.SellTaxPercent ?? 0) * 100,
                pool.LiquidityUsd,
                settings.CapitalUsd))
        };
    }

    /// <summary>GoPlus 只支持部分链：不支持的链无法审计，也就不能确认不是蜜罐，直接不纳入。</summary>
    private static bool IsAuditable(string chainId)
    {
        var canonical = ChainRegistry.Normalize(chainId);
        return canonical == "solana" || !string.IsNullOrEmpty(ChainRegistry.ToGoPlusChainId(canonical));
    }

    /// <summary>
    /// 代币安全审计，直接复用链上工具的字段映射但不走工具入口：工具入口检出高危会发确认级告警并锁住同名标的的交易联动门，
    /// 而雷达扫的是搜索命中的任意同名代币，不能让它们触发告警。结果缓存，避免每轮重复请求。
    /// </summary>
    private Task<TokenSecurityReport?> GetTokenAuditAsync(string chainId, string tokenAddress, CancellationToken cancellationToken) =>
        memoryCache.GetOrCreateAsync<TokenSecurityReport?>($"ArbitrageRadar:audit:{chainId}:{tokenAddress}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = AuditCacheDuration;

            var canonical = ChainRegistry.Normalize(chainId);
            if (canonical == "solana")
            {
                var solana = await goPlusClient.GetSolanaTokenSecurityAsync(tokenAddress, cancellationToken);
                return solana is null ? null : CryptoOnChainTools.MapSolanaSecurityReport(tokenAddress, solana);
            }

            var evm = await goPlusClient.GetTokenSecurityAsync(canonical, tokenAddress, cancellationToken);
            return evm is null ? null : CryptoOnChainTools.MapToSecurityReport(canonical, tokenAddress, evm);
        });
}
