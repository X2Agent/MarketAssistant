using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Hedge;

public partial class HedgeGroupService
{
    private sealed record PreparedLeg(HedgeLegPlan Plan, OrderSide Side, decimal ReferencePrice);

    /// <param name="Legs">按实际开仓顺序排列</param>
    private sealed record PreparedHedge(
        HedgePlan Plan, IReadOnlyList<PreparedLeg> Legs, AlignedQuantity Quantity, HedgeConfirmationRequest Request);

    /// <summary>实时重估的结果：扣费后年化，以及两条腿的参考价、（永续腿的）持仓量与跨所的入场价差（bps）。</summary>
    private sealed record Revaluation(
        decimal NetAnnualizedPercent, decimal LongPrice, decimal ShortPrice,
        decimal? LongOpenInterestUsd, decimal? ShortOpenInterestUsd, decimal? EntrySpreadBps);

    /// <summary>
    /// 预检：全部在发出任何订单之前完成，失败只返回原因。
    /// 顺序是先便宜的本地判断（停机、环境、规则能力），再查实时行情重估，最后才逐条腿查交易所的持仓、余额与容量。
    /// </summary>
    private async Task<(PreparedHedge? Prepared, string? Rejection)> PrepareAsync(HedgePlan plan, CancellationToken ct)
    {
        await _haltState.EnsureLoadedAsync(ct).ConfigureAwait(false);
        if (_haltState.IsHalted)
            return (null, "交易已紧急停止，不能开对冲组；请先在交易台恢复");

        if (plan.LongLeg.Environment == plan.ShortLeg.Environment)
            return (null, "两条腿落在同一个交易环境：同一合约的多空会净额抵消，不是对冲");

        if (plan.LongLeg.Environment.IsTestnet != plan.ShortLeg.Environment.IsTestnet)
            return (null, "一条腿在实盘、另一条在测试环境：测试环境的仓位不对冲实盘风险，两条腿必须同为实盘或同为测试环境");

        var configured = _runtimes.ConfiguredEnvironments;
        var runtimes = new Dictionary<TradingEnvironment, TradingVenueRuntime>();
        foreach (var environment in new[] { plan.LongLeg.Environment, plan.ShortLeg.Environment })
        {
            if (!configured.Contains(environment))
                return (null, $"{TradingEnvironmentService.GetDisplayName(environment)} 尚未配置，不能开这条腿");

            var runtime = _runtimes.GetRuntime(environment);
            if (runtime.InstrumentRules is null)
                return (null, $"{TradingEnvironmentService.GetDisplayName(environment)} 不提供下单规则查询，无法对齐两条腿的数量");

            runtimes[environment] = runtime;
        }

        var (revaluation, rejection) = await RevalueAsync(plan, ct).ConfigureAwait(false);
        if (revaluation is null)
            return (null, rejection);

        var legs = new[]
        {
            new PreparedLeg(plan.LongLeg, OrderSide.Buy, revaluation.LongPrice),
            new PreparedLeg(plan.ShortLeg, OrderSide.Sell, revaluation.ShortPrice)
        };

        var rules = new List<(string Venue, InstrumentRules Rules, decimal Price)>();
        foreach (var leg in legs)
        {
            rules.Add((
                TradingEnvironmentService.GetDisplayName(leg.Plan.Environment),
                await runtimes[leg.Plan.Environment].InstrumentRules!
                    .GetInstrumentRulesAsync(leg.Plan.Symbol, ct).ConfigureAwait(false),
                leg.ReferencePrice));
        }

        var quantity = HedgeQuantityAligner.Align(plan.NotionalUsd, rules);
        if (quantity.Failure is not null)
            return (null, quantity.Failure);

        var existingByEnvironment = await ExistingHedgeNotionalByEnvironmentAsync(ct).ConfigureAwait(false);
        var confirmationLegs = new Dictionary<PreparedLeg, HedgeConfirmationLeg>();
        var warnings = new List<string>();
        foreach (var leg in legs)
        {
            var environment = leg.Plan.Environment;
            var runtime = runtimes[environment];
            var environmentName = TradingEnvironmentService.GetDisplayName(environment);

            // 单向持仓下，对冲腿方向与已有仓位相反会被执行器当成「平仓」，悄悄减掉用户原有的仓位；
            // 同方向则会与原仓位合并，无法独立管理这一腿。所以合约腿要求该环境该合约当前空仓
            if (environment.IsFutures)
            {
                var positions = await runtime.ExchangeClient.GetPositionsAsync(leg.Plan.Symbol, ct).ConfigureAwait(false);
                if (positions.Any(position =>
                        position.Symbol.Equals(leg.Plan.Symbol, StringComparison.OrdinalIgnoreCase) && position.PositionAmt != 0))
                {
                    return (null, $"{environmentName} 已有 {leg.Plan.Symbol} 持仓，对冲腿会与它合并，请先平掉或换一个标的");
                }

                if (runtime.FundingIncome is null)
                    warnings.Add($"{environmentName} 不提供资金费流水查询：这条腿收付的资金费不会计入对冲组的净盈亏");
            }

            // 未成交的挂单日后成交会混进对冲腿（合约）或锁住现货余额让平仓失败，仓位检查看不到它
            var openOrders = await runtime.ExchangeClient.GetOpenOrdersAsync(leg.Plan.Symbol, ct).ConfigureAwait(false);
            if (openOrders.Count > 0)
                return (null, $"{environmentName} 的 {leg.Plan.Symbol} 还有 {openOrders.Count} 笔未成交订单，会与对冲腿混在一起，请先撤销");

            var legNotional = quantity.Quantity * leg.ReferencePrice;
            var capacity = await runtime.RiskManager.ValidateHedgeLegAsync(
                leg.Plan.Symbol, leg.Side, legNotional, existingByEnvironment.GetValueOrDefault(environment), ct).ConfigureAwait(false);
            if (!capacity.Passed)
                return (null, $"{environmentName}：{capacity.Reason}");

            if (_alertGate.IsGated(MarketType.Crypto, leg.Plan.Symbol, TradingEnvironmentKeys.From(environment)))
                warnings.Add($"{environmentName} 的 {leg.Plan.Symbol} 存在触发中的紧急告警，请先确认风险再批准");

            var riskConfig = await runtime.DataService.LoadRiskConfigAsync(ct).ConfigureAwait(false);
            var leverage = Math.Max(1, riskConfig.FuturesLeverage);
            confirmationLegs[leg] = new HedgeConfirmationLeg(
                environment, leg.Plan.Symbol, leg.Side, quantity.Quantity, leg.ReferencePrice,
                environment.IsFutures ? legNotional / leverage : legNotional,
                environment.IsFutures ? 100m / leverage - ArbitrageCostModel.MaintenanceMarginPercent : null);
        }

        // 先开持仓量较小的一腿；期现套利的现货腿没有持仓量，永续腿先开。持仓量缺失时空头腿先开
        var shortFirst = revaluation.LongOpenInterestUsd is not { } longOpenInterest
                         || revaluation.ShortOpenInterestUsd is not { } shortOpenInterest
                         || shortOpenInterest <= longOpenInterest;
        PreparedLeg[] ordered = shortFirst ? [legs[1], legs[0]] : [legs[0], legs[1]];

        var settings = _settings.CurrentSetting.ArbitrageRadar;
        var firstLegFeeBps = ordered[0].Plan.Environment.IsFutures ? settings.PerpTakerFeeBps : settings.SpotTakerFeeBps;
        var worstCase = quantity.Quantity * revaluation.ShortPrice
                        * (2 * firstLegFeeBps + 2 * ArbitrageCostModel.SlippageBpsPerExecution) / 10_000m;

        var request = new HedgeConfirmationRequest(
            plan.Kind, plan.BaseAsset, [.. ordered.Select(leg => confirmationLegs[leg])],
            plan.RadarNetAnnualizedPercent, revaluation.NetAnnualizedPercent, worstCase, warnings,
            revaluation.EntrySpreadBps);
        return (new PreparedHedge(plan, ordered, quantity, request), null);
    }

    /// <summary>
    /// 用实时行情重估这个组合：只保留两条腿所在的场所，重新跑一遍雷达同一套候选与成本模型，
    /// 组合已不成立（资金费方向变了、场所没有该合约、取不到行情）或扣费后年化不为正都拒绝。
    /// </summary>
    private async Task<(Revaluation? Result, string? Rejection)> RevalueAsync(HedgePlan plan, CancellationToken ct)
    {
        var perpLegs = new[] { plan.ShortLeg, plan.LongLeg }.Where(leg => leg.Environment.IsFutures).ToList();
        var venueNames = perpLegs.Select(leg => DerivativesVenues.Of(leg.Environment.Venue)).ToHashSet(StringComparer.Ordinal);
        var live = await _derivatives.GetAsync(plan.BaseAsset, ct).ConfigureAwait(false);
        var scoped = new CrossVenueDerivatives
        {
            Symbol = live.Symbol,
            Venues = [.. live.Venues.Where(quote => quote.Status == VenueDataStatus.Available && venueNames.Contains(quote.Venue))]
        };

        var isSpotPerp = plan.Kind == HedgeKind.SpotPerpCarry;
        decimal? spotPrice = null;
        if (isSpotPerp)
            spotPrice = (await _marketData.Get24hrTickerAsync(plan.BaseAsset + "USDT", ct).ConfigureAwait(false))?.LastPrice;

        var shortVenue = DerivativesVenues.Of(plan.ShortLeg.Environment.Venue);
        var longVenue = isSpotPerp ? null : DerivativesVenues.Of(plan.LongLeg.Environment.Venue);
        var kind = isSpotPerp ? ArbitrageKind.SpotPerpCarry : ArbitrageKind.FundingSpread;
        var candidate = FundingCandidateFinder.Find(scoped, spotPrice).FirstOrDefault(item =>
            item.Kind == kind && item.IncomeLeg.Venue == shortVenue && item.PayLeg?.Venue == longVenue);
        if (candidate is null)
            return (null, "实时行情下这个组合已不成立（资金费方向变化、场所没有该合约或行情取不到），请等下一次雷达扫描");

        var settings = _settings.CurrentSetting.ArbitrageRadar;
        var (firstLegFee, secondLegFee) = isSpotPerp
            ? (settings.SpotTakerFeeBps, settings.PerpTakerFeeBps)
            : (settings.PerpTakerFeeBps, settings.PerpTakerFeeBps);
        var analysis = ArbitrageCostModel.AnalyzeFundingCarry(new FundingCarryInput(
            kind, candidate.GrossAnnualizedPercent, firstLegFee, secondLegFee, settings.CapitalUsd, settings.Leverage,
            candidate.SmallerOpenInterestUsd, null, null, candidate.BasisPercent, candidate.EntrySpreadBps));
        if (analysis.NetAnnualizedPercent is not > 0)
            return (null, $"按实时行情重估，扣费后年化为 {analysis.NetAnnualizedPercent:0.0}%，不再有利可图");

        var shortPrice = candidate.IncomeLeg.MarkPrice;
        var longPrice = isSpotPerp ? spotPrice : candidate.PayLeg?.MarkPrice;
        if (shortPrice is not > 0 || longPrice is not > 0)
            return (null, "取不到两条腿的参考价，无法折算数量");

        return (new Revaluation(
            analysis.NetAnnualizedPercent.Value, longPrice.Value, shortPrice.Value,
            candidate.PayLeg?.OpenInterestUsd, candidate.IncomeLeg.OpenInterestUsd, candidate.EntrySpreadBps), null);
    }

    /// <summary>各环境已持有的对冲腿名义本金：对冲上限按环境、按累计衡量。</summary>
    private async Task<Dictionary<TradingEnvironment, decimal>> ExistingHedgeNotionalByEnvironmentAsync(CancellationToken ct)
    {
        var groups = await _repository.GetByStatesAsync(HedgeGroup.ActiveStates, ct).ConfigureAwait(false);
        return groups
            .SelectMany(group => group.Legs)
            .Where(leg => leg.Status == HedgeLegStatus.Open)
            .GroupBy(leg => leg.Environment)
            .ToDictionary(grouping => grouping.Key, grouping => grouping.Sum(leg => leg.Notional));
    }
}
