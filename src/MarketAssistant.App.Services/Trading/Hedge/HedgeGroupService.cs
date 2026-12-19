using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Market;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Services.Settings;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>
/// 对冲组服务：把「一多一空」两条腿当作一个整体开仓、监控与平仓。
/// 腿的订单经各环境自己的 <see cref="TradeExecutor"/> 发出，所以风控、幂等下单、成交记录与持仓对账都沿用现有链路；
/// 本服务只负责组级的事：预检（实时重估、数量对齐、容量与保证金）、用户确认、状态机推进、回滚与孤腿处理。
/// 新增场所不改本类：场所只要提供 <see cref="MarketAssistant.Trading.Abstractions.IInstrumentRules"/> 并有已配置的交易环境即可。
/// </summary>
/// <remarks>
/// <para>
/// <b>持久化先行</b>：用户批准后、第一笔订单发出之前先写入对冲组（状态 <see cref="HedgeState.OpeningFirstLeg"/>），
/// 进程崩溃后由 <c>HedgeMonitor</c> 据此对账，不会有「订单在交易所、本地没有记录」的盲区。
/// </para>
/// <para>
/// <b>开仓顺序</b>：先开持仓量较小（流动性较差、更可能被拒或滑点大）的一腿；它失败时没有任何敞口，无需回滚。
/// 第二腿失败则立即以 reduceOnly 市价平掉第一腿，最多重试 3 次；仍平不掉进入 <see cref="HedgeState.Orphaned"/> 并发 Critical 告警。
/// 订单状态未知（请求可能已落地）时禁止自动重试，直接转 Orphaned 等人工核对。
/// </para>
/// </remarks>
public partial class HedgeGroupService
{
    private const int CloseRetryAttempts = 2;

    private readonly HedgeGroupRepository _repository;
    private readonly TradingRuntimes _runtimes;
    private readonly TradingHaltState _haltState;
    private readonly CryptoDerivativesAggregator _derivatives;
    private readonly BinanceMarketDataService _marketData;
    private readonly IUserSettingService _settings;
    private readonly IAlertCenterService _alertCenter;
    private readonly IAlertGate _alertGate;
    private readonly ILogger<HedgeGroupService> _logger;
    private readonly ResiliencePipeline<LegFill> _closePipeline;

    /// <summary>开仓串行：两次点击或两个机会同时开仓会同时读到同一份容量与持仓快照。</summary>
    private readonly SemaphoreSlim _openGate = new(1, 1);

    /// <summary>平仓串行：与开仓分开，等待人工确认期间不会挡住孤腿的处理。</summary>
    private readonly SemaphoreSlim _closeGate = new(1, 1);

    public HedgeGroupService(
        TradingSchemaInitializer schema,
        TradingRuntimes runtimes,
        TradingHaltState haltState,
        CryptoDerivativesAggregator derivatives,
        BinanceMarketDataService marketData,
        IUserSettingService settings,
        IAlertCenterService alertCenter,
        IAlertGate alertGate,
        ILoggerFactory loggerFactory,
        TimeSpan? closeRetryDelay = null)
    {
        _repository = new HedgeGroupRepository(schema, loggerFactory.CreateLogger<HedgeGroupRepository>());
        _runtimes = runtimes;
        _haltState = haltState;
        _derivatives = derivatives;
        _marketData = marketData;
        _settings = settings;
        _alertCenter = alertCenter;
        _alertGate = alertGate;
        _logger = loggerFactory.CreateLogger<HedgeGroupService>();

        // 平仓失败的重试用 Polly 管线，不手写循环；只重试暂时性失败（网络类与其他异常），
        // 被风控 / 用户拒绝、订单状态未知都不重试——后者重试可能重复下单
        _closePipeline = new ResiliencePipelineBuilder<LegFill>()
            .AddRetry(new RetryStrategyOptions<LegFill>
            {
                MaxRetryAttempts = CloseRetryAttempts,
                Delay = closeRetryDelay ?? TimeSpan.FromSeconds(2),
                BackoffType = DelayBackoffType.Constant,
                ShouldHandle = args => ValueTask.FromResult(args.Outcome.Result is { Outcome: LegOutcome.Rejected, Retryable: true })
            })
            .Build();
    }

    /// <summary>
    /// 开仓前的人工确认入口。应用层订阅后弹出对冲批准框；没有订阅者或用户拒绝都不开仓（fail-closed）。
    /// </summary>
    public event Func<HedgeConfirmationRequest, Task<bool>>? ConfirmationRequested;

    /// <summary>任一对冲组的状态或腿发生变化（含监控推进资金费）时触发，界面据此刷新列表。</summary>
    public event Action? GroupsChanged;

    internal HedgeGroupRepository Repository => _repository;

    /// <summary>全部对冲组，最新的在前。</summary>
    public virtual async Task<IReadOnlyList<HedgeGroup>> GetGroupsAsync(CancellationToken ct = default) =>
        await _repository.GetAllAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// 开一个对冲组：预检 → 用户确认 → 持久化 → 双腿开仓。
    /// 预检拒绝与用户拒绝时没有订单发出、也不落库，<see cref="HedgeOpenResult.Group"/> 为 null。
    /// </summary>
    /// <remarks>本类的公开入口为 virtual，供 ViewModel 单元测试替换。</remarks>
    public virtual async Task<HedgeOpenResult> OpenAsync(HedgePlan plan, CancellationToken ct = default)
    {
        await _openGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (prepared, rejection) = await PrepareAsync(plan, ct).ConfigureAwait(false);
            if (prepared is null)
                return HedgeOpenResult.Rejected(rejection!);

            var confirmation = ConfirmationRequested;
            if (confirmation is null)
                return HedgeOpenResult.Rejected("对冲开仓需要人工确认，但当前没有确认入口");

            if (!await confirmation(prepared.Request).ConfigureAwait(false))
                return HedgeOpenResult.Declined("已取消：未批准对冲开仓");

            return await ExecuteOpenAsync(prepared, ct).ConfigureAwait(false);
        }
        finally
        {
            _openGate.Release();
        }
    }

    private void NotifyGroupsChanged() => GroupsChanged?.Invoke();

    /// <summary>
    /// 上报对冲告警。告警通道失败只记日志——状态已先落库，不能因为通知发不出去让状态机半途中断。
    /// Critical 告警同时登记确认级联动门，作用域限定在仍有敞口的那条腿所在环境。
    /// </summary>
    private async Task RaiseAlertAsync(
        HedgeGroup group, AlertLevel level, string title, string content, HedgeLeg? exposedLeg, CancellationToken ct)
    {
        try
        {
            var requireConfirmation = level == AlertLevel.Critical && exposedLeg is not null;
            await _alertCenter.RaiseAlertAsync(new AlertEvent
            {
                MarketType = MarketType.Crypto,
                Symbol = group.BaseAsset + "USDT",
                Level = level,
                Source = AlertSource.Risk,
                Title = AlertTitle(group, title),
                Content = content,
                TradingImpact = requireConfirmation ? AlertTradingImpact.RequireConfirmation : AlertTradingImpact.None,
                Scope = requireConfirmation ? TradingEnvironmentKeys.From(exposedLeg!.Environment) : string.Empty
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "对冲告警上报失败: {GroupId} {Title}", group.Id, title);
        }
    }

    internal static string Describe(HedgeGroup group) =>
        $"{group.Kind.GetDescription()} {group.BaseAsset}";
}
