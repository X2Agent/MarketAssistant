using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 紧急停止（kill switch）结果：供 UI 展示执行摘要。
/// </summary>
public sealed record EmergencyStopResult(bool Success, string Message, int PausedStrategyCount);

/// <summary>
/// 全部平仓结果：逐标的执行，单个失败不影响其余标的。
/// </summary>
public sealed record CloseAllPositionsResult(
    bool Success, string Message, int ClosedSymbolCount, IReadOnlyList<string> Failures);

/// <summary>
/// 紧急停止服务（kill switch）：成熟产品必须具备的资金安全总闸。
/// </summary>
/// <remarks>
/// <para>两条相互独立的路径，由用户按场景选择：</para>
/// <list type="bullet">
/// <item><see cref="StopStrategiesAndOrdersAsync"/>：停止全部已配置环境的监控 + 暂停全部策略 + 撤销本应用条件单与限价挂单 +
/// 登记持久化停机标记。持仓保留，由用户自行决定去留。</item>
/// <item><see cref="CloseAllPositionsAsync"/>：在先完成上述停机的前提下，逐环境、逐标的市价平仓
/// （合约 reduceOnly / 现货卖出非 USDT 资产）。有滑点风险，必须由用户显式触发。</item>
/// </list>
/// <para>停机标记持久化且全局生效（覆盖所有环境）：重启后策略不会自动复活，风控拒单，监控拒绝启动。</para>
/// <para>多环境并行时逐环境隔离失败：某个环境的数据库或交易所异常不能挡住其它环境停机，
/// 停机标记始终会登记，由风控拒单兜底；只有"监控未能完整停止"会中止（在途订单可能仍在执行）。</para>
/// </remarks>
public sealed class EmergencyStopService(
    TradingRuntimes runtimes,
    TradingHaltState haltState,
    ILogger<EmergencyStopService> logger)
{
    /// <summary>紧急平仓的策略标识（交易记录中可追溯来源）。</summary>
    public const string EmergencyCloseStrategyId = "emergency-close";

    /// <summary>紧急停止与全部平仓会影响的环境：全部已配置环境。供确认框列出清单。</summary>
    public IReadOnlyList<TradingEnvironment> AffectedEnvironments => runtimes.ConfiguredEnvironments;

    /// <summary>
    /// 停止全部策略并撤销本应用挂单（不平仓）。
    /// 已停机时再次调用不重复登记停机与告警，但仍会重新暂停残余策略、撤销挂单：
    /// 上一次可能有环境处理失败（结果会提示稍后重试），重试不能是空操作。
    /// </summary>
    public async Task<EmergencyStopResult> StopStrategiesAndOrdersAsync(
        string reason, CancellationToken ct = default)
    {
        await haltState.EnsureLoadedAsync(ct).ConfigureAwait(false);
        var alreadyHalted = haltState.IsHalted && !haltState.HasLoadError;

        var configuredRuntimes = runtimes.GetConfiguredRuntimes();

        // 任一环境的监控未能完整停止（存在在途策略任务）时中止停机：在途订单可能仍在执行，
        // 此时登记停机会造成"以为停了其实还在跑"的错觉
        var notStopped = new List<string>();
        foreach (var runtime in configuredRuntimes.Where(runtime => runtime.Monitor.IsRunning))
        {
            if (await TryStopMonitorAsync(runtime).ConfigureAwait(false))
                continue;

            notStopped.Add(TradingEnvironmentService.GetDisplayName(runtime.Environment));
        }

        if (notStopped.Count > 0)
        {
            logger.LogError("紧急停止中止：市场监控未能在超时内停止，存在在途策略任务: {Environments}", notStopped);
            return new EmergencyStopResult(
                false,
                $"存在正在执行的策略任务，{string.Join("、", notStopped)} 的监控未能及时停止，紧急停止已中止。请稍后重试",
                0);
        }

        var pausedCount = 0;
        var cancelledOrderCount = 0;
        var failedEnvironments = new List<string>();
        foreach (var runtime in configuredRuntimes)
        {
            try
            {
                var outcome = await PauseStrategiesAndCancelOrdersAsync(runtime, ct).ConfigureAwait(false);
                pausedCount += outcome.PausedStrategies;
                cancelledOrderCount += outcome.CancelledOrders;
                if (outcome.FailedCancellations > 0)
                    failedEnvironments.Add(TradingEnvironmentService.GetDisplayName(runtime.Environment));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单个环境失败不中止整体停机：停机标记仍会登记，失败环境的策略由风控拒单兜底
                logger.LogError(ex, "紧急停止时处理环境失败: {Environment}", runtime.Environment);
                failedEnvironments.Add(TradingEnvironmentService.GetDisplayName(runtime.Environment));
            }
        }

        if (!alreadyHalted)
        {
            await haltState.HaltAsync(reason, ct).ConfigureAwait(false);
            // 停机是全局的，告警只发一条；没有已配置环境时没有任何东西在运行，无需告警
            if (configuredRuntimes.Count > 0)
                await configuredRuntimes[0].RiskAlerts.NotifyTradingHaltedSafeAsync(reason).ConfigureAwait(false);
        }

        logger.LogWarning(
            "紧急停止完成（已停机后重试={AlreadyHalted}）：暂停 {Count} 个策略，撤销 {Orders} 笔挂单，覆盖 {EnvironmentCount} 个环境，失败 {Failed}",
            alreadyHalted, pausedCount, cancelledOrderCount, configuredRuntimes.Count, failedEnvironments);

        var message = alreadyHalted
            ? $"交易已处于紧急停止状态：{haltState.HaltReason}。已重新核对：暂停 {pausedCount} 个残余策略，撤销 {cancelledOrderCount} 笔本应用挂单"
            : $"已停止 {pausedCount} 个策略，撤销本应用条件单与 {cancelledOrderCount} 笔限价挂单，新订单将被拒绝";
        if (failedEnvironments.Count > 0)
            message += $"。以下环境处理失败（新订单仍会被风控拒绝，请稍后重试或手动处理）：{string.Join("、", failedEnvironments)}";

        return new EmergencyStopResult(true, message, pausedCount);
    }

    private async Task<bool> TryStopMonitorAsync(TradingVenueRuntime runtime)
    {
        try
        {
            return await runtime.Monitor.TryStopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "紧急停止时停止监控失败: {Environment}", runtime.Environment);
            return false;
        }
    }

    /// <param name="PausedStrategies">本次暂停的策略数</param>
    /// <param name="CancelledOrders">本次撤销的本应用普通挂单数（不含条件单，条件单由对账撤销）</param>
    /// <param name="FailedCancellations">撤销失败的普通挂单数，需要用户去交易所手动撤销</param>
    private sealed record EnvironmentStopOutcome(int PausedStrategies, int CancelledOrders, int FailedCancellations);

    /// <summary>暂停一个环境的全部策略，让条件单对账撤掉孤儿单，并撤销本应用挂出的限价挂单。</summary>
    private async Task<EnvironmentStopOutcome> PauseStrategiesAndCancelOrdersAsync(
        TradingVenueRuntime runtime, CancellationToken ct)
    {
        var activeStrategies = await runtime.Strategies
            .GetStrategiesByStatusAsync(StrategyStatus.Active, ct)
            .ConfigureAwait(false);

        var pausedCount = 0;
        foreach (var strategy in activeStrategies)
        {
            try
            {
                await runtime.Strategies.UpdateStrategyStatusAsync(strategy.Id, StrategyStatus.Paused, ct)
                    .ConfigureAwait(false);
                pausedCount++;
            }
            catch (Exception ex)
            {
                // 单个策略暂停失败不中止整体停机：停机标记仍会登记，失败策略由风控拒单兜底
                logger.LogError(ex, "紧急停止时暂停策略失败: {StrategyId}", strategy.Id);
            }
        }

        // 全部策略已暂停：对账会把交易所侧条件单识别为孤儿单并撤销
        await runtime.ConditionOrders.ReconcileSafeAsync().ConfigureAwait(false);

        // 普通挂单（"MA" 前缀的限价 / Post-Only）不在对账范围内：停机后它们仍可能成交带来新敞口，
        // 现货挂单还会锁定基础币，让随后的全部平仓卖不出。逐单隔离，一单撤失败不挡住其余；
        // 不是本应用下的单（前缀不符）一律不碰
        var openOrders = await runtime.ExchangeClient.GetOpenOrdersAsync(null, ct).ConfigureAwait(false);
        var cancelledOrders = 0;
        var failedCancellations = 0;
        foreach (var order in openOrders.Where(order =>
                     order.ClientOrderId.StartsWith(TradeExecutor.OrderClientOrderIdPrefix, StringComparison.Ordinal)))
        {
            try
            {
                await runtime.ExchangeClient.CancelOrderAsync(order.Symbol, order.OrderId, ct).ConfigureAwait(false);
                cancelledOrders++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedCancellations++;
                logger.LogError(
                    ex, "紧急停止时撤销挂单失败: {Environment} {Symbol} {OrderId}",
                    runtime.Environment, order.Symbol, order.OrderId);
            }
        }

        return new EnvironmentStopOutcome(pausedCount, cancelledOrders, failedCancellations);
    }

    /// <summary>
    /// 停止策略并全部平仓。先执行 <see cref="StopStrategiesAndOrdersAsync"/>，
    /// 再逐环境、逐标的市价平仓；单个环境或标的失败不影响其余，最终汇总告警。
    /// </summary>
    public async Task<CloseAllPositionsResult> CloseAllPositionsAsync(
        string reason, CancellationToken ct = default)
    {
        var stopResult = await StopStrategiesAndOrdersAsync(reason, ct).ConfigureAwait(false);
        if (!stopResult.Success)
            return new CloseAllPositionsResult(false, stopResult.Message, 0, []);

        var failures = new List<string>();
        var closedCount = 0;

        foreach (var runtime in runtimes.GetConfiguredRuntimes())
        {
            var environmentName = TradingEnvironmentService.GetDisplayName(runtime.Environment);

            List<PositionInfo> positions;
            try
            {
                positions = await runtime.Portfolio.GetCurrentPositionsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "紧急全部平仓：获取持仓失败: {Environment}", runtime.Environment);
                failures.Add($"{environmentName}: 获取持仓失败，请手动在交易所处理持仓");
                continue;
            }

            foreach (var position in positions.Where(position => position.Quantity > 0))
            {
                try
                {
                    // 多头卖出、空头买入；requireClose 保证合约下只减仓不反向开仓
                    var side = position.IsShort ? OrderSide.Buy : OrderSide.Sell;
                    var result = await runtime.Executor.ExecuteEmergencyCloseAsync(
                        position.Symbol, side, position.Quantity, position.CurrentPrice, ct).ConfigureAwait(false);

                    if (result.Success)
                    {
                        closedCount++;
                        logger.LogWarning(
                            "紧急全部平仓成功: {Environment} {Symbol} {Side} 数量 {Qty}",
                            runtime.Environment, position.Symbol, side, position.Quantity);
                    }
                    else
                    {
                        failures.Add($"{environmentName} {position.Symbol}: {result.ErrorMessage}");
                        logger.LogError(
                            "紧急全部平仓失败: {Environment} {Symbol} {Error}",
                            runtime.Environment, position.Symbol, result.ErrorMessage);
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{environmentName} {position.Symbol}: {ex.Message}");
                    logger.LogError(ex, "紧急全部平仓异常: {Environment} {Symbol}", runtime.Environment, position.Symbol);
                }
            }
        }

        var message = failures.Count == 0
            ? $"已停止全部策略并平掉 {closedCount} 个标的的持仓"
            : $"已停止全部策略，平仓 {closedCount} 个标的，{failures.Count} 项失败（请手动处理）：{string.Join("；", failures)}";

        logger.LogWarning("紧急全部平仓完成: {Message}", message);
        return new CloseAllPositionsResult(failures.Count == 0, message, closedCount, failures);
    }

    /// <summary>
    /// 解除紧急停止。策略保持暂停状态——是否恢复自动交易由用户逐个显式启用，
    /// 不提供"一键全部恢复"，避免解除停止的瞬间所有策略同时复工。
    /// </summary>
    public async Task ResumeAsync(CancellationToken ct = default)
    {
        await haltState.ResumeAsync(ct).ConfigureAwait(false);
        logger.LogInformation("紧急停止已解除，策略保持暂停，等待用户逐个启用");
    }
}