using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>一条腿在交易所此刻的读数。现货腿没有强平价，为 0。</summary>
public sealed record LegReading(bool Exists, decimal Quantity, decimal MarkPrice, decimal LiquidationPrice)
{
    public static LegReading Absent { get; } = new(false, 0, 0, 0);
}

/// <summary>一次维护的结果：对冲组最新状态，以及仍持有的各腿读数（键为腿序号）。</summary>
public sealed record HedgeMaintenance(HedgeGroup Group, IReadOnlyDictionary<int, LegReading> Readings);

/// <summary>
/// 持有期间的维护：对账（腿还在不在交易所）、资金费记账、中断恢复与孤腿的人工收尾。
/// 状态只由各腿的状态决定（<see cref="ConvergeAsync"/>），对账、恢复与人工处理都收敛到同一处，不各写一套判断。
/// </summary>
public partial class HedgeGroupService
{
    private const string OrphanTitle = "对冲孤腿";
    private const string ExitAdviceTitle = "对冲建议退出";
    private const string ImbalanceTitle = "对冲净敞口失衡";

    /// <summary>
    /// 维护一个持有中或孤腿的对冲组：读各腿在交易所的实际状态并对账，再累加资金费。
    /// 与用户的平仓共用 <c>_closeGate</c>，拿不到就跳过这一轮返回 null——平仓途中腿会逐条消失，
    /// 此时对账会把它误判成被外部平掉，资金费累加也不能与结算并发。
    /// 读取失败向上抛出，绝不当作「腿已不在」。
    /// </summary>
    internal async Task<HedgeMaintenance?> MaintainAsync(string groupId, CancellationToken ct)
    {
        if (!await _closeGate.WaitAsync(0, ct).ConfigureAwait(false))
            return null;

        try
        {
            var group = await _repository.GetAsync(groupId, ct).ConfigureAwait(false);
            if (group is not { IsHeld: true })
                return null;

            var readings = await ReadHeldLegsAsync(group, ct).ConfigureAwait(false);
            await CloseGoneLegsAsync(group, readings, ct).ConfigureAwait(false);
            if (group.IsHeld)
                await AccrueFundingAsync(group, ct).ConfigureAwait(false);

            return new HedgeMaintenance(group, readings);
        }
        finally
        {
            _closeGate.Release();
        }
    }

    /// <summary>
    /// 收敛进程中断留下的中间态：开仓或回滚途中中断的组、平仓途中中断的组，都按各腿的实际状态重新判定。
    /// 订单是否已成交取决于中断发生在哪一步，只有人才能核对，所以结果通常是孤腿并告警。
    /// 两把闸都拿到才说明没有开仓或平仓正在进行——只看「忙不忙」的快照会把正在推进的正常流程误判成中断。
    /// </summary>
    internal async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        if (!await _openGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        try
        {
            if (!await _closeGate.WaitAsync(0, ct).ConfigureAwait(false))
                return;

            try
            {
                var interrupted = await _repository.GetByStatesAsync(
                    [HedgeState.OpeningFirstLeg, HedgeState.OpeningSecondLeg, HedgeState.RollingBack, HedgeState.Closing],
                    ct).ConfigureAwait(false);
                foreach (var group in interrupted)
                    await RecoverGroupAsync(group, ct).ConfigureAwait(false);
            }
            finally
            {
                _closeGate.Release();
            }
        }
        finally
        {
            _openGate.Release();
        }
    }

    /// <summary>逐组恢复，一个组读不到交易所不能挡住其余组。</summary>
    private async Task RecoverGroupAsync(HedgeGroup group, CancellationToken ct)
    {
        try
        {
            var readings = await ReadHeldLegsAsync(group, ct).ConfigureAwait(false);
            await CloseGoneLegsAsync(group, readings, ct, converge: false).ConfigureAwait(false);
            await ConvergeAsync(group, $"进程在「{group.State.GetDescription()}」途中中断，已按交易所实际状态重新核对", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "对冲组中断恢复失败，下一轮重试: {GroupId}", group.Id);
        }
    }

    /// <summary>
    /// 用户在交易所核对并处理完孤腿后的收尾：仍记为持有的腿必须已不在交易所，订单状态未知的腿记为没有成交，随后结算。
    /// 未知的腿到底有没有成交本类无从判断，所以这是一个人工确认动作，不自动执行。
    /// </summary>
    public virtual async Task<HedgeCloseResult> ResolveOrphanAsync(string groupId, CancellationToken ct = default)
    {
        await _closeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var group = await _repository.GetAsync(groupId, ct).ConfigureAwait(false)
                        ?? throw new FriendlyException("对冲组不存在");
            if (group.State != HedgeState.Orphaned)
                throw new FriendlyException($"对冲组当前状态为「{group.State.GetDescription()}」，不需要处理");

            var readings = await ReadHeldLegsAsync(group, ct).ConfigureAwait(false);
            var stillHeld = group.Legs.FirstOrDefault(leg => readings.GetValueOrDefault(leg.Index)?.Exists == true);
            if (stillHeld is not null)
            {
                throw new FriendlyException(
                    $"{TradingEnvironmentService.GetDisplayName(stillHeld.Environment)} 的 {stillHeld.Symbol} 在交易所仍有持仓，" +
                    "请先平仓（用「平仓」，或在交易所手动平掉）再标记已处理");
            }

            await CloseGoneLegsAsync(group, readings, ct, converge: false).ConfigureAwait(false);
            foreach (var leg in group.Legs.Where(leg => leg.Status == HedgeLegStatus.Pending))
            {
                leg.Status = HedgeLegStatus.Failed;
                await _repository.UpdateLegAsync(leg, ct).ConfigureAwait(false);
            }

            group.ExitReason = "人工处理孤腿";
            await ConvergeAsync(group, "孤腿已由人工核对处理；订单状态未知的腿按没有成交记，净盈亏不含它", ct).ConfigureAwait(false);
            return new HedgeCloseResult(true, group, group.State == HedgeState.Closed
                ? $"已结算，净盈亏 {group.NetPnlUsd:+0.00;-0.00;0.00} USDT"
                : "已处理，没有敞口");
        }
        finally
        {
            _closeGate.Release();
        }
    }

    /// <summary>读取全部「记为持有」的腿在交易所的当前状态。任何一条读取失败都向上抛出。</summary>
    private async Task<Dictionary<int, LegReading>> ReadHeldLegsAsync(HedgeGroup group, CancellationToken ct)
    {
        var readings = new Dictionary<int, LegReading>();
        foreach (var leg in group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open))
            readings[leg.Index] = await ReadLegAsync(leg, ct).ConfigureAwait(false);

        return readings;
    }

    /// <summary>
    /// 把已不在交易所的腿记为已平仓（被强平或在交易所手动平掉，平仓价按行情价估算），做最后一次资金费核对，再收敛组的状态。
    /// 没有腿消失时什么也不做。
    /// </summary>
    private async Task CloseGoneLegsAsync(
        HedgeGroup group, IReadOnlyDictionary<int, LegReading> readings, CancellationToken ct, bool converge = true)
    {
        var gone = group.Legs.Where(leg => readings.TryGetValue(leg.Index, out var reading) && !reading.Exists).ToList();
        if (gone.Count == 0)
            return;

        var referencePrice = await ReferencePriceAsync(group, gone, ct).ConfigureAwait(false);
        foreach (var leg in gone)
        {
            ApplyCloseFill(leg, new LegFill(LegOutcome.Filled, leg.FilledQuantity, referencePrice, 0, null, false), 0);
            await _repository.UpdateLegAsync(leg, ct).ConfigureAwait(false);
            await AccrueFinalFundingAsync(group, leg, ct).ConfigureAwait(false);
        }

        var names = string.Join("、", gone.Select(leg => TradingEnvironmentService.GetDisplayName(leg.Environment)));
        group.ExitReason ??= "交易所侧已平仓（手动平仓、紧急平仓或被强平）";
        AppendNote(group, $"{names} 的腿已不在交易所（被强平或手动平掉），平仓价按行情价估算，净盈亏仅供参考");
        if (converge)
            await ConvergeAsync(group, $"{names} 的腿已不在交易所，另一侧没有了对冲", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 按各腿的状态把对冲组收敛到确定的状态：全部持有 → 持有中；只剩部分持有，或没有持有但还有状态未知的腿 → 孤腿；
    /// 没有任何持有且两腿都成交过 → 结算；开仓没完成且已无敞口 → 开仓失败。
    /// </summary>
    /// <param name="cause">孤腿的原因，也并入结算与失败的备注。</param>
    private async Task ConvergeAsync(HedgeGroup group, string cause, CancellationToken ct)
    {
        var held = group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open).ToList();
        var unknown = group.Legs.FirstOrDefault(leg => leg.Status == HedgeLegStatus.Pending);

        if (held.Count == group.Legs.Count)
        {
            if (group.State == HedgeState.Open)
                return;

            group.State = HedgeState.Open;
            group.ExitReason = null;
            group.StateNote = cause;
            await SaveAsync(group, ct).ConfigureAwait(false);
            return;
        }

        if (held.Count > 0 || unknown is not null)
        {
            await MarkOrphanedAsync(group, held.FirstOrDefault() ?? unknown!, cause, ct).ConfigureAwait(false);
            return;
        }

        if (group.Legs.All(leg => leg.FilledQuantity > 0))
        {
            await SettleAsync(group, ct).ConfigureAwait(false);
            return;
        }

        group.State = HedgeState.Failed;
        var loss = group.Legs.Sum(leg => leg.RealizedPnl - leg.Fee);
        AppendNote(group, $"{cause}；开仓没有完成、已无敞口，损失约 {-loss:F2} USDT");
        await SaveAsync(group, ct).ConfigureAwait(false);
        await ReleaseAlertsAsync(group, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 一条腿在交易所的当前读数：合约看同向持仓，现货看基础币余额是否不少于腿的数量
    /// （余额按币种合计，该币种的其他持仓会掩盖卖出，这是现货腿存在性判断的固有限制）。
    /// </summary>
    internal async Task<LegReading> ReadLegAsync(HedgeLeg leg, CancellationToken ct)
    {
        var client = _runtimes.GetRuntime(leg.Environment).ExchangeClient;
        if (leg.Environment.IsFutures)
        {
            var positions = await client.GetPositionsAsync(leg.Symbol, ct).ConfigureAwait(false);
            var position = positions.FirstOrDefault(candidate =>
                candidate.Symbol.Equals(leg.Symbol, StringComparison.OrdinalIgnoreCase)
                && (leg.OpenSide == OrderSide.Buy ? candidate.PositionAmt > 0 : candidate.PositionAmt < 0));
            return position is null
                ? LegReading.Absent
                : new LegReading(
                    true, Math.Abs(position.PositionAmt),
                    position.MarkPrice > 0 ? position.MarkPrice : position.EntryPrice, position.LiquidationPrice);
        }

        var baseAsset = CryptoSymbolConverter.ExtractBaseCurrency(leg.Symbol);
        var account = await client.GetAccountInfoAsync(ct).ConfigureAwait(false);
        var held = account.Balances
            .Where(balance => balance.Asset.Equals(baseAsset, StringComparison.OrdinalIgnoreCase))
            .Sum(balance => balance.Free + balance.Locked);
        if (held < leg.FilledQuantity)
            return LegReading.Absent;

        var price = (await _marketData.Get24hrTickerAsync(leg.Symbol, ct).ConfigureAwait(false))?.LastPrice ?? leg.AveragePrice;
        return new LegReading(true, leg.FilledQuantity, price, 0);
    }

    /// <summary>这条腿在交易所是否还持有。</summary>
    internal async Task<bool> LegExistsAsync(HedgeLeg leg, CancellationToken ct) =>
        (await ReadLegAsync(leg, ct).ConfigureAwait(false)).Exists;

    /// <summary>
    /// 累加持有中各条合约腿的资金费。按腿逐条隔离：一个场所的流水查不到，不能让另一个场所的记账也停下，
    /// 查不到时水位不动，下一轮从同一位置重试，不会漏也不会重复。
    /// </summary>
    private async Task AccrueFundingAsync(HedgeGroup group, CancellationToken ct)
    {
        var changed = false;
        foreach (var leg in group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open))
        {
            var before = leg.FundingSettledThrough;
            try
            {
                await AccrueLegFundingAsync(group, leg, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "对冲腿资金费核对失败，下一轮重试: {GroupId}#{Index}", group.Id, leg.Index);
            }

            changed |= leg.FundingSettledThrough != before;
        }

        if (changed)
            NotifyGroupsChanged();
    }

    /// <summary>
    /// 把一条合约腿自水位以来实际收付的资金费累加进腿并推进水位。没有 <see cref="TradingVenueRuntime.FundingIncome"/> 能力的场所
    /// 跳过，这条腿的资金费不进净盈亏。调用方必须持有 <c>_closeGate</c>（或在开仓流程里独占该组）：累加是读—改—写。
    /// 查询起点含水位本身，所以只取严格晚于水位的流水，已计入的那一笔不会再计一次。
    /// </summary>
    private async Task AccrueLegFundingAsync(HedgeGroup group, HedgeLeg leg, CancellationToken ct)
    {
        var source = _runtimes.GetRuntime(leg.Environment).FundingIncome;
        if (source is null || !leg.Environment.IsFutures || leg.FilledQuantity <= 0)
            return;

        var since = leg.FundingSettledThrough ?? group.OpenedAt;
        var payments = (await source.GetFundingIncomeAsync(leg.Symbol, since, ct).ConfigureAwait(false))
            .Where(payment => payment.SettledAt > since)
            .ToList();
        if (payments.Count == 0)
            return;

        var amount = payments.Sum(payment => payment.AmountUsd);
        var through = payments.Max(payment => payment.SettledAt);
        await _repository.AddFundingAsync(leg.GroupId, leg.Index, amount, through, ct).ConfigureAwait(false);
        leg.FundingCollectedUsd += amount;
        leg.FundingSettledThrough = through;
    }

    /// <summary>腿平掉后的最后一次资金费核对。失败只在组备注里提示：平仓本身已经成功，不能因此回滚或挡住结算。</summary>
    private async Task AccrueFinalFundingAsync(HedgeGroup group, HedgeLeg leg, CancellationToken ct)
    {
        try
        {
            await AccrueLegFundingAsync(group, leg, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "对冲腿平仓后核对资金费失败: {GroupId}#{Index}", group.Id, leg.Index);
            AppendNote(group, $"{TradingEnvironmentService.GetDisplayName(leg.Environment)} 的资金费最后一次核对失败，净盈亏可能漏记最近一期");
        }
    }

    /// <summary>上报「建议退出」告警：只提示，不动仓位，也不登记联动门。</summary>
    internal Task RaiseExitAdviceAsync(HedgeGroup group, string content, CancellationToken ct) =>
        RaiseAlertAsync(group, AlertLevel.Warning, ExitAdviceTitle, content, null, ct);

    /// <summary>解除建议退出告警的合并状态，条件再次出现时可以立即重新告警。</summary>
    internal Task ClearExitAdviceAsync(HedgeGroup group, CancellationToken ct) =>
        ClearAlertAsync(group, ExitAdviceTitle, ct);

    /// <summary>上报「净敞口失衡」告警：只提示，不动仓位，也不登记联动门。</summary>
    internal Task RaiseImbalanceAsync(HedgeGroup group, string content, CancellationToken ct) =>
        RaiseAlertAsync(group, AlertLevel.Warning, ImbalanceTitle, content, null, ct);

    /// <summary>解除净敞口失衡告警的合并状态，失衡再次出现时可以立即重新告警。</summary>
    internal Task ClearImbalanceAsync(HedgeGroup group, CancellationToken ct) =>
        ClearAlertAsync(group, ImbalanceTitle, ct);

    /// <summary>组结束（结算或失败）后释放它登记过的全部告警与联动门：孤腿告警按敞口所在环境登记，两条腿的环境都要清。</summary>
    private async Task ReleaseAlertsAsync(HedgeGroup group, CancellationToken ct)
    {
        await ClearAlertAsync(group, OrphanTitle, ct).ConfigureAwait(false);
        await ClearAlertAsync(group, ExitAdviceTitle, ct).ConfigureAwait(false);
        await ClearAlertAsync(group, ImbalanceTitle, ct).ConfigureAwait(false);
    }

    private async Task ClearAlertAsync(HedgeGroup group, string title, CancellationToken ct)
    {
        try
        {
            foreach (var scope in group.Legs.Select(leg => TradingEnvironmentKeys.From(leg.Environment)).Append(string.Empty).Distinct())
            {
                await _alertCenter.RaiseAlertClearedAsync(
                    AlertSource.Risk, MarketType.Crypto, group.BaseAsset + "USDT", AlertTitle(group, title), scope, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "对冲告警解除失败: {GroupId} {Title}", group.Id, title);
        }
    }

    private static string AlertTitle(HedgeGroup group, string title) => $"{title}（{group.Id[..8]}）";

    private static void AppendNote(HedgeGroup group, string note) =>
        group.StateNote = string.IsNullOrEmpty(group.StateNote) ? note : $"{group.StateNote}；{note}";
}
