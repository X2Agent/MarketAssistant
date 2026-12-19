using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Hedge;

public partial class HedgeGroupService
{
    private enum LegOutcome
    {
        /// <summary>已成交。</summary>
        Filled,

        /// <summary>明确没有成交（被风控、用户或交易所拒绝，或本地校验失败）。</summary>
        Rejected,

        /// <summary>订单状态未知：请求可能已落地，禁止自动重试，也不能当作没下成。</summary>
        Unknown
    }

    /// <param name="Quantity">实际到手 / 实际平掉的数量（现货买入已扣除以基础币计的手续费）</param>
    /// <param name="Retryable">暂时性失败（网络类、其他异常），平仓时值得重试</param>
    private sealed record LegFill(LegOutcome Outcome, decimal Quantity, decimal Price, decimal FeeUsd, string? Error, bool Retryable);

    /// <summary>
    /// 持久化 → 开第一腿 → 开第二腿。每次状态变化都先落库再继续，崩溃后能据库中状态对账。
    /// </summary>
    private async Task<HedgeOpenResult> ExecuteOpenAsync(PreparedHedge prepared, CancellationToken ct)
    {
        var plan = prepared.Plan;
        var groupId = Guid.NewGuid().ToString("N");
        var group = new HedgeGroup
        {
            Id = groupId,
            Kind = plan.Kind,
            BaseAsset = plan.BaseAsset,
            NotionalUsd = plan.NotionalUsd,
            RadarRecordKey = plan.RadarRecordKey,
            RadarNetAnnualizedPercent = plan.RadarNetAnnualizedPercent,
            State = HedgeState.OpeningFirstLeg,
            OpenedAt = DateTimeOffset.UtcNow,
            Legs =
            [
                .. prepared.Legs.Select((leg, index) => new HedgeLeg
                {
                    GroupId = groupId,
                    Index = index,
                    Environment = leg.Plan.Environment,
                    Symbol = leg.Plan.Symbol,
                    OpenSide = leg.Side,
                    TargetQuantity = prepared.Quantity.Quantity,
                    Status = HedgeLegStatus.Pending
                })
            ]
        };
        await _repository.InsertAsync(group, ct).ConfigureAwait(false);
        NotifyGroupsChanged();

        var (first, second) = (group.Legs[0], group.Legs[1]);
        var firstFill = await PlaceLegAsync(group, first, prepared.Legs[0].ReferencePrice, close: false, ct).ConfigureAwait(false);
        if (firstFill.Outcome == LegOutcome.Unknown)
            return await MarkOrphanedAsync(group, first, $"第一腿下单状态未知：{firstFill.Error}", ct).ConfigureAwait(false);

        if (firstFill.Outcome == LegOutcome.Rejected)
        {
            first.Status = HedgeLegStatus.Failed;
            group.State = HedgeState.Failed;
            group.StateNote = $"第一腿被拒绝，没有任何敞口：{firstFill.Error}";
            await SaveAsync(group, ct).ConfigureAwait(false);
            await RaiseAlertAsync(group, AlertLevel.Warning, "对冲开仓失败", $"{Describe(group)}：{group.StateNote}", null, ct).ConfigureAwait(false);
            return new HedgeOpenResult(false, group, group.StateNote);
        }

        ApplyOpenFill(first, firstFill);
        group.State = HedgeState.OpeningSecondLeg;
        await SaveAsync(group, ct).ConfigureAwait(false);

        // 第一腿部分成交时，第二腿按它实际到手的数量对齐，两条腿才对得上
        second.TargetQuantity = HedgeQuantityAligner.AlignDown(first.FilledQuantity, prepared.Quantity.Step);
        if (second.TargetQuantity < prepared.Quantity.MinQuantity)
        {
            return await RollBackAsync(
                group, first, prepared.Legs[0].ReferencePrice,
                $"第一腿只成交了 {first.FilledQuantity}，不足以开出第二腿", ct).ConfigureAwait(false);
        }

        var secondFill = await PlaceLegAsync(group, second, prepared.Legs[1].ReferencePrice, close: false, ct).ConfigureAwait(false);
        if (secondFill.Outcome == LegOutcome.Unknown)
            return await MarkOrphanedAsync(group, first, $"第二腿下单状态未知，两条腿的实际状态需要人工核对：{secondFill.Error}", ct).ConfigureAwait(false);

        if (secondFill.Outcome == LegOutcome.Rejected)
        {
            second.Status = HedgeLegStatus.Failed;
            return await RollBackAsync(
                group, first, prepared.Legs[0].ReferencePrice, $"第二腿被拒绝：{secondFill.Error}", ct).ConfigureAwait(false);
        }

        ApplyOpenFill(second, secondFill);
        group.State = HedgeState.Open;
        group.StateNote = null;

        // 第二腿成交量不足第一腿（部分成交）：把第一腿多出的部分平掉，尽量让两条腿等量
        var excess = first.FilledQuantity - second.FilledQuantity;
        if (excess > 0)
            group.StateNote = await TrimExcessAsync(group, first, excess, prepared, ct).ConfigureAwait(false);

        await SaveAsync(group, ct).ConfigureAwait(false);
        await RaiseAlertAsync(
            group, AlertLevel.Info, "对冲已开仓",
            $"{Describe(group)}：{first.Environment.Venue} {first.OpenSide} {first.FilledQuantity} @ {first.AveragePrice}，" +
            $"{second.Environment.Venue} {second.OpenSide} {second.FilledQuantity} @ {second.AveragePrice}", null, ct).ConfigureAwait(false);
        return new HedgeOpenResult(true, group, "对冲已开仓");
    }

    /// <summary>第二腿失败：以 reduceOnly 市价平掉第一腿。平成功是 Failed（只亏手续费与滑点），平不掉是 Orphaned。</summary>
    private async Task<HedgeOpenResult> RollBackAsync(
        HedgeGroup group, HedgeLeg first, decimal referencePrice, string cause, CancellationToken ct)
    {
        group.State = HedgeState.RollingBack;
        group.StateNote = cause;
        await SaveAsync(group, ct).ConfigureAwait(false);

        if (!await CloseLegAsync(group, first, referencePrice, ct).ConfigureAwait(false))
            return await MarkOrphanedAsync(group, first, $"{cause}；回滚第一腿也失败，需要人工平仓", ct).ConfigureAwait(false);

        group.State = HedgeState.Failed;
        var loss = first.RealizedPnl - first.Fee;
        group.StateNote = $"{cause}；第一腿已回滚，损失约 {-loss:F2} USDT";
        await SaveAsync(group, ct).ConfigureAwait(false);
        await RaiseAlertAsync(group, AlertLevel.Warning, "对冲开仓失败，已回滚", $"{Describe(group)}：{group.StateNote}", null, ct).ConfigureAwait(false);
        return new HedgeOpenResult(false, group, group.StateNote);
    }

    /// <summary>
    /// 平掉第一腿多出的数量；失败不影响组状态，只在备注里提醒两腿数量不一致。
    /// 削减量按下单步长向下取整，不足最小下单量的差额（现货手续费以基础币扣除留下的零头）交易所下不了单，不削减也不告警。
    /// </summary>
    private async Task<string?> TrimExcessAsync(
        HedgeGroup group, HedgeLeg first, decimal excess, PreparedHedge prepared, CancellationToken ct)
    {
        var quantity = HedgeQuantityAligner.AlignDown(excess, prepared.Quantity.Step);
        if (quantity < prepared.Quantity.MinQuantity)
            return null;

        var trimLeg = new HedgeLeg
        {
            GroupId = first.GroupId,
            Index = first.Index,
            Environment = first.Environment,
            Symbol = first.Symbol,
            OpenSide = first.OpenSide,
            FilledQuantity = quantity,
            AveragePrice = first.AveragePrice
        };
        var fill = await PlaceLegAsync(group, trimLeg, prepared.Legs[0].ReferencePrice, close: true, ct).ConfigureAwait(false);
        if (fill.Outcome != LegOutcome.Filled)
            return $"两条腿数量不一致：第一腿多出 {excess}，削减失败（{fill.Error}），请人工处理";

        first.FilledQuantity -= fill.Quantity;
        first.Fee += fill.FeeUsd;
        first.RealizedPnl += (fill.Price - first.AveragePrice) * fill.Quantity * (first.OpenSide == OrderSide.Buy ? 1 : -1);
        await _repository.UpdateLegAsync(first, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// 平仓：两条腿并发 reduceOnly 市价平仓，各自独立重试，互不拖累——一条平不掉不能让另一条也不平。
    /// 全部平掉则结算净盈亏；只平掉一条是单腿暴露，转 Orphaned 并发 Critical 告警。
    /// </summary>
    public virtual async Task<HedgeCloseResult> CloseAsync(string groupId, string reason, CancellationToken ct = default)
    {
        await _closeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var group = await _repository.GetAsync(groupId, ct).ConfigureAwait(false)
                        ?? throw new FriendlyException("对冲组不存在");
            if (!group.IsHeld)
                throw new FriendlyException($"对冲组当前状态为「{group.State.GetDescription()}」，不能平仓");

            var openLegs = group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open).ToList();
            if (openLegs.Count == 0)
                throw new FriendlyException("这个对冲组没有已确认持仓的腿，无法自动平仓；请在交易所核对实际持仓后手动处理");

            group.State = HedgeState.Closing;
            group.ExitReason = reason;
            await SaveAsync(group, ct).ConfigureAwait(false);

            var referencePrice = await ReferencePriceAsync(group, openLegs, ct).ConfigureAwait(false);
            var results = await Task.WhenAll(
                openLegs.Select(leg => CloseLegAsync(group, leg, referencePrice, ct))).ConfigureAwait(false);

            foreach (var leg in openLegs.Where(leg => leg.Status == HedgeLegStatus.Closed))
                await AccrueFinalFundingAsync(group, leg, ct).ConfigureAwait(false);

            var remaining = openLegs.Where((_, index) => !results[index]).ToList();
            var cause = remaining.Count > 0
                ? $"平仓未完成：{string.Join("、", remaining.Select(leg => TradingEnvironmentService.GetDisplayName(leg.Environment)))} 的腿没有平掉"
                : "已知持仓的腿都已平掉，但还有订单状态未知的腿，需人工核对";
            await ConvergeAsync(group, cause, ct).ConfigureAwait(false);

            return group.State == HedgeState.Closed
                ? new HedgeCloseResult(true, group, $"已平仓，净盈亏 {group.NetPnlUsd:+0.00;-0.00;0.00} USDT")
                : new HedgeCloseResult(group.State == HedgeState.Failed, group, group.StateNote ?? cause);
        }
        finally
        {
            _closeGate.Release();
        }
    }

    /// <summary>平仓结算：净盈亏 = 两腿已实现盈亏 − 手续费 + 资金费净额；持有不足 1 小时的组年化没有意义，留空。</summary>
    private async Task SettleAsync(HedgeGroup group, CancellationToken ct)
    {
        var closedAt = DateTimeOffset.UtcNow;
        var netPnl = group.Legs.Sum(leg => leg.RealizedPnl - leg.Fee + leg.FundingCollectedUsd);
        var holdingDays = (decimal)(closedAt - group.OpenedAt).TotalDays;
        var notional = group.Legs.Where(leg => leg.FilledQuantity > 0).Select(leg => leg.Notional).DefaultIfEmpty(group.NotionalUsd).Max();

        group.State = HedgeState.Closed;
        group.ClosedAt = closedAt;
        group.NetPnlUsd = netPnl;
        group.NetAnnualizedPercent = holdingDays >= 1m / 24 && notional > 0 ? netPnl / notional * 100m * 365m / holdingDays : null;
        await SaveAsync(group, ct).ConfigureAwait(false);
        await ReleaseAlertsAsync(group, ct).ConfigureAwait(false);
        await RaiseAlertAsync(
            group, AlertLevel.Info, "对冲已平仓",
            $"{Describe(group)}：净盈亏 {netPnl:+0.00;-0.00;0.00} USDT，持有 {holdingDays:0.0} 天" +
            (group.NetAnnualizedPercent is { } annualized ? $"，净年化 {annualized:+0.0;-0.0;0.0}%" : string.Empty),
            null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 平仓、对账估价用的参考价：币安现货最新价；币安没有这个交易对（只在 OKX、Hyperliquid 上市的币）时取各腿开仓均价。
    /// 它只用于风控估值与「腿已消失」时的估算平仓价，真实成交价以交易所回报为准。
    /// </summary>
    private async Task<decimal> ReferencePriceAsync(HedgeGroup group, IReadOnlyCollection<HedgeLeg> legs, CancellationToken ct)
    {
        try
        {
            if ((await _marketData.Get24hrTickerAsync(group.BaseAsset + "USDT", ct).ConfigureAwait(false))?.LastPrice is { } price)
                return price;
        }
        catch (BinanceInvalidSymbolException)
        {
            // 币安现货没有这个交易对不是故障，取开仓均价
        }

        return legs.Average(leg => leg.AveragePrice);
    }

    /// <summary>
    /// 平一条腿（含 Polly 重试）。成交则回写成交摘要；被拒时先确认这条腿是否还在——
    /// 被强平或已在交易所手动平掉的腿无需也无法再平，按参考价估算并在备注里说明。
    /// </summary>
    /// <returns>这条腿已不再持仓为 true；仍可能有敞口（含只平掉一部分）为 false。</returns>
    private async Task<bool> CloseLegAsync(HedgeGroup group, HedgeLeg leg, decimal referencePrice, CancellationToken ct)
    {
        var fill = await _closePipeline.ExecuteAsync(
            async token => await PlaceLegAsync(group, leg, referencePrice, close: true, token).ConfigureAwait(false), ct).ConfigureAwait(false);

        if (fill.Outcome == LegOutcome.Filled)
        {
            // 现货买入的手续费以基础币扣除，持仓不是步长的整数倍，交易所只能按步长卖出；不足一个步长的零头不算没平完。合约腿数量恒为步长的整数倍
            var dustBelow = leg.Environment.IsFutures
                ? 0m
                : (await _runtimes.GetRuntime(leg.Environment).InstrumentRules!
                    .GetInstrumentRulesAsync(leg.Symbol, ct).ConfigureAwait(false)).QuantityStep;
            var heldBefore = leg.FilledQuantity;
            ApplyCloseFill(leg, fill, dustBelow);
            await _repository.UpdateLegAsync(leg, ct).ConfigureAwait(false);

            if (leg.Status == HedgeLegStatus.Closed && heldBefore > fill.Quantity)
                AppendNote(group, $"{TradingEnvironmentService.GetDisplayName(leg.Environment)} 平仓后账户里留下 {heldBefore - fill.Quantity} {group.BaseAsset}（不足一个下单步长，卖不出去），请自行处理");

            return leg.Status == HedgeLegStatus.Closed;
        }

        if (fill.Outcome != LegOutcome.Rejected || await LegExistsAsync(leg, ct).ConfigureAwait(false))
            return false;

        ApplyCloseFill(leg, new LegFill(LegOutcome.Filled, leg.FilledQuantity, referencePrice, 0, null, false), 0);
        group.StateNote = $"{TradingEnvironmentService.GetDisplayName(leg.Environment)} 的腿已不在交易所（被强平或手动平掉），平仓价按参考价估算";
        await _repository.UpdateLegAsync(leg, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>经执行器发出一笔腿的市价单（开仓或 reduceOnly 平仓），把执行结果归成三种确定的结局。</summary>
    private async Task<LegFill> PlaceLegAsync(
        HedgeGroup group, HedgeLeg leg, decimal referencePrice, bool close, CancellationToken ct)
    {
        var runtime = _runtimes.GetRuntime(leg.Environment);
        var result = await runtime.Executor.ExecuteOrderAsync(
            leg.Symbol, close ? leg.CloseSide : leg.OpenSide, OrderType.Market,
            close ? leg.FilledQuantity : leg.TargetQuantity, referencePrice,
            strategyId: HedgeOrderTag.For(group.Id),
            aiReasoning: $"对冲组 {group.Id[..8]}（{Describe(group)}）{(close ? "平仓" : "开仓")}",
            requireClose: close, ct: ct).ConfigureAwait(false);

        if (result.Success && result.Record is { ExecutedQty: > 0 } record)
        {
            // 现货买入的手续费常以基础币扣除：实际到手要减掉它，否则平仓会卖出比持有更多的币
            var received = record.ExecutedQty;
            if (!close && !leg.Environment.IsFutures
                && record.CommissionAsset.Equals(group.BaseAsset, StringComparison.OrdinalIgnoreCase))
            {
                received -= record.Commission;
            }

            return new LegFill(LegOutcome.Filled, received, record.ExecutedPrice, FeeUsd(record, group.BaseAsset), null, false);
        }

        // 没有成交量的「成功」或订单状态未知：订单可能仍在交易所，不能当作没下成
        if (result.Success || result.FailureCategory == TradeFailureCategory.OrderStateUnknown)
            return new LegFill(LegOutcome.Unknown, 0, 0, 0, result.ErrorMessage ?? "订单状态未知", false);

        return new LegFill(
            LegOutcome.Rejected, 0, 0, 0, result.ErrorMessage ?? "下单失败",
            result.FailureCategory is TradeFailureCategory.Network or TradeFailureCategory.Other);
    }

    /// <summary>手续费折成 USDT：稳定币直接用，基础币按成交价折算，其余（如 BNB 抵扣）按设置里的现货费率估算。</summary>
    private decimal FeeUsd(TradeRecord record, string baseAsset)
    {
        if (record.Commission <= 0)
            return 0;

        if (record.CommissionAsset is "USDT" or "USDC")
            return record.Commission;

        if (record.CommissionAsset.Equals(baseAsset, StringComparison.OrdinalIgnoreCase))
            return record.Commission * record.ExecutedPrice;

        return record.ExecutedQty * record.ExecutedPrice * _settings.CurrentSetting.ArbitrageRadar.SpotTakerFeeBps / 10_000m;
    }

    private static void ApplyOpenFill(HedgeLeg leg, LegFill fill)
    {
        leg.FilledQuantity = fill.Quantity;
        leg.AveragePrice = fill.Price;
        leg.Fee += fill.FeeUsd;
        leg.Status = HedgeLegStatus.Open;
    }

    /// <summary>
    /// 回写一笔平仓成交。盈亏与手续费累加（削减、分几笔平仓都在同一条腿上记账，不能后一笔覆盖前一笔）。
    /// 只平掉一部分时腿保持持有、持仓量扣减为剩余；剩余不足 <paramref name="dustBelow"/> 的零头视为已平完，
    /// 此时持仓量保持原值（结算按它取名义本金）。
    /// </summary>
    private static void ApplyCloseFill(HedgeLeg leg, LegFill fill, decimal dustBelow)
    {
        var closed = Math.Min(fill.Quantity, leg.FilledQuantity);
        leg.ClosePrice = fill.Price;
        leg.Fee += fill.FeeUsd;
        leg.RealizedPnl += (fill.Price - leg.AveragePrice) * closed * (leg.OpenSide == OrderSide.Buy ? 1 : -1);

        var residual = leg.FilledQuantity - closed;
        if (residual > 0 && residual >= dustBelow)
        {
            leg.FilledQuantity = residual;
            return;
        }

        leg.Status = HedgeLegStatus.Closed;
    }

    /// <summary>转孤腿并告警：只剩单边敞口（或状态不明），自动处理到此为止，交给人工。</summary>
    internal async Task<HedgeOpenResult> MarkOrphanedAsync(HedgeGroup group, HedgeLeg exposedLeg, string note, CancellationToken ct)
    {
        group.State = HedgeState.Orphaned;
        group.StateNote = note;
        await SaveAsync(group, ct).ConfigureAwait(false);
        await RaiseAlertAsync(
            group, AlertLevel.Critical, OrphanTitle,
            $"{Describe(group)}：{note}。请在交易所核对两条腿的实际持仓，并在「对冲组」里处理。", exposedLeg, ct).ConfigureAwait(false);
        return new HedgeOpenResult(false, group, note);
    }

    /// <summary>
    /// 腿先于组落库：腿是事实，组状态是对它们的归纳。进程恰好在两次写之间中断时，库里是「状态落后于腿」，
    /// 可由 <see cref="RecoverInterruptedAsync"/> 按腿收敛；反过来「状态已推进、腿还是旧的」就会让成交的腿无人管。
    /// </summary>
    private async Task SaveAsync(HedgeGroup group, CancellationToken ct)
    {
        foreach (var leg in group.Legs)
            await _repository.UpdateLegAsync(leg, ct).ConfigureAwait(false);
        await _repository.UpdateGroupAsync(group, ct).ConfigureAwait(false);
        NotifyGroupsChanged();
    }
}
