using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

public partial class RiskManager
{
    /// <summary>
    /// 对冲腿独占闸门：本环境该合约上还有未平的对冲腿时拒绝，否则为 null。
    /// 调用方负责放过对冲自己的订单（含平仓与回滚）。
    /// </summary>
    private async Task<RiskCheckResult?> CheckHedgeLegExclusivityAsync(string instrumentSymbol, CancellationToken ct)
    {
        var occupying = await _dataService.FindLiveHedgeGroupAsync(instrumentSymbol, ct).ConfigureAwait(false);
        if (occupying is null)
            return null;

        return RiskCheckResult.Reject(
            $"本环境的 {instrumentSymbol} 有未平的对冲腿（{occupying.Kind.GetDescription()} {occupying.BaseAsset}，{occupying.State.GetDescription()}），" +
            "为避免打乱对冲，已拒绝非对冲订单；请先在「交易台 · 策略运行 · 对冲组」里平仓");
    }

    /// <summary>
    /// 对冲单腿开仓的风控：紧急停止、API 健康、最小金额、对冲名义上限、保证金（或现货买入资金）充足、回撤与日亏损熔断。
    /// 不含方向性闸门——单笔 / 总仓位 / 名义敞口按净方向衡量，对「一多一空」没有意义，用 <see cref="RiskConfig.MaxHedgeNotionalPercent"/> 单独约束；
    /// 资金费护栏也不适用（对冲的目的就是收资金费，临结算时开仓不是过错）。
    /// 结果只有放行与拒绝，不要求逐单确认：整组已在对冲确认框里批准。
    /// </summary>
    /// <param name="existingHedgeNotionalUsd">本环境已持有的对冲腿名义本金合计，由对冲服务从对冲组表汇总传入。</param>
    /// <remarks>virtual 供对冲服务的单元测试替换。</remarks>
    public virtual async Task<RiskCheckResult> ValidateHedgeLegAsync(
        string instrumentSymbol, OrderSide side, decimal notionalUsd, decimal existingHedgeNotionalUsd,
        CancellationToken ct = default)
    {
        await _haltState.EnsureLoadedAsync(ct).ConfigureAwait(false);
        if (_haltState.IsHalted)
            return RiskCheckResult.Reject("交易已紧急停止，对冲不能开新仓；如需离场请使用「全部平仓」");

        var config = await _dataService.LoadRiskConfigAsync(ct).ConfigureAwait(false);
        if (config.ApiFailureThreshold > 0 && _apiHealthMonitor.IsUnhealthy(config.ApiFailureThreshold))
        {
            return RiskCheckResult.Reject(
                $"交易所 API 在最近窗口内连续失败（阈值 {config.ApiFailureThreshold} 次），已暂停自动交易");
        }

        if (notionalUsd < config.MinOrderAmount)
            return RiskCheckResult.Reject($"对冲腿名义 {notionalUsd:F2} USDT 低于最小限额 {config.MinOrderAmount} USDT");

        // 风控路径必须实时估值，与 ValidateOrderAsync 同口径；取不到账户信息直接拒绝（fail-closed），
        // 异常不能外抛：第二腿的风控异常会让开仓流程跳过回滚，第一腿变成无人管的孤腿
        AccountBalanceSummary portfolio;
        try
        {
            portfolio = await _portfolioService.GetAccountBalanceSummaryAsync(ct, useCache: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "获取账户信息用于对冲风控校验失败，拒绝开腿（fail-closed）: {InstrumentSymbol}", instrumentSymbol);
            return RiskCheckResult.Reject("无法获取账户信息，风控拒绝开对冲腿");
        }

        var totalUsdt = portfolio.TotalValueUSDT;
        if (totalUsdt <= 0)
            return RiskCheckResult.Reject("账户权益为 0，无法开对冲腿");

        if (config.MaxHedgeNotionalPercent > 0)
        {
            var projectedPercent = (existingHedgeNotionalUsd + notionalUsd) / totalUsdt * 100;
            if (projectedPercent > config.MaxHedgeNotionalPercent)
            {
                return RiskCheckResult.Reject(
                    $"本环境对冲腿名义将达权益的 {projectedPercent:F1}%，超过限额 {config.MaxHedgeNotionalPercent}%" +
                    $"（已持有 {existingHedgeNotionalUsd:N0} USDT）");
            }
        }

        // 合约占用保证金 = 名义 / 杠杆（杠杆取执行器开仓前会设置的值）；现货买入需要全额资金，现货卖出（做空腿不存在）无资金要求
        var availableUsdt = portfolio.Assets
            .Where(asset => asset.Asset.Equals("USDT", StringComparison.OrdinalIgnoreCase))
            .Sum(asset => asset.Free);
        if (_exchangeClient.IsFutures)
        {
            var requiredMargin = notionalUsd / Math.Max(1, config.FuturesLeverage);
            if (requiredMargin > availableUsdt)
            {
                return RiskCheckResult.Reject(
                    $"开 {notionalUsd:N0} USDT 的合约腿需要保证金约 {requiredMargin:N2} USDT（{config.FuturesLeverage}x），可用余额仅 {availableUsdt:N2} USDT");
            }
        }
        else if (side == OrderSide.Buy && notionalUsd > availableUsdt)
        {
            return RiskCheckResult.Reject($"买入 {notionalUsd:N0} USDT 的现货腿，可用余额仅 {availableUsdt:N2} USDT");
        }

        var todayStats = await _dataService.GetTodayStatsAsync(ct).ConfigureAwait(false);
        return await CheckLossBreakersAsync(config, totalUsdt, todayStats, ct).ConfigureAwait(false)
               ?? RiskCheckResult.Pass();
    }

    /// <summary>
    /// 回撤熔断与日亏损熔断：只约束开仓侧，退出单与平仓腿不经过这里。
    /// 回撤峰值取最近 30 天滚动窗口，历史峰值自动"过期"，无需手动重置；
    /// 日亏损只在账户总值达到有意义的最小阈值时计算，避免极小余额（如 0.01 USDT）的百分比爆炸误触发熔断。
    /// </summary>
    /// <returns>触发熔断时的拒绝结果；都未触发为 null。</returns>
    private async Task<RiskCheckResult?> CheckLossBreakersAsync(
        RiskConfig config, decimal totalUsdt, DailyStats todayStats, CancellationToken ct)
    {
        if (config.MaxDrawdownPercent > 0)
        {
            var peakValue = await _dataService
                .GetPeakAccountValueAsync(DateTime.UtcNow.AddDays(-30), ct)
                .ConfigureAwait(false);
            if (peakValue > 0)
            {
                var drawdownPercent = (peakValue - totalUsdt) / peakValue * 100;
                if (drawdownPercent >= config.MaxDrawdownPercent)
                    return RiskCheckResult.Reject(
                        $"账户回撤 {drawdownPercent:F1}% 已达熔断阈值 {config.MaxDrawdownPercent}%，停止交易");
            }
        }

        const decimal MinMeaningfulTotalUsdt = 10m;
        if (totalUsdt >= MinMeaningfulTotalUsdt)
        {
            var dailyLossPercent = Math.Abs(todayStats.TotalPnl) / totalUsdt * 100;
            if (todayStats.TotalPnl < 0 && dailyLossPercent >= config.MaxDailyLossPercent)
                return RiskCheckResult.Reject(
                    $"今日亏损 {dailyLossPercent:F1}% 已达上限 {config.MaxDailyLossPercent}%");
        }

        return null;
    }
}
