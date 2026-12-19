using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading.Hedge;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 应用级对冲开仓确认服务：以单例生命周期订阅 <see cref="HedgeGroupService.ConfirmationRequested"/>，
/// 通过 <see cref="IDialogService.ShowHedgeApprovalAsync"/> 弹出全局批准框，不依赖任何页面的存活。
/// 与 <see cref="TradeConfirmationService"/> 同一套 fail-closed 语义：60 秒无操作、关闭窗口、Esc、
/// 无法获取活动窗口（如最小化到托盘）都视为拒绝，并弹通知提醒。
/// 对冲开仓由 <see cref="HedgeGroupService"/> 串行放行，同一时刻最多一个批准框，这里不再重复加闸。
/// </summary>
public sealed class HedgeConfirmationService : IDisposable
{
    private const int ConfirmationTimeoutSeconds = 60;

    private readonly HedgeGroupService _hedgeService;
    private readonly IDialogService _dialogService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<HedgeConfirmationService> _logger;

    public HedgeConfirmationService(
        HedgeGroupService hedgeService,
        IDialogService dialogService,
        INotificationService notificationService,
        ILogger<HedgeConfirmationService> logger)
    {
        _hedgeService = hedgeService;
        _dialogService = dialogService;
        _notificationService = notificationService;
        _logger = logger;
        _hedgeService.ConfirmationRequested += OnConfirmationRequestedAsync;
    }

    private async Task<bool> OnConfirmationRequestedAsync(HedgeConfirmationRequest confirmation)
    {
        // 超时通过取消令牌主动关闭模态批准框：只靠 Task.WhenAny 竞争会让窗口留在屏幕上，
        // 用户随后点击“批准”的结果被丢弃，误以为已经开仓。批准框置顶显示（见 DialogService）。
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(ConfirmationTimeoutSeconds));
        var request = HedgeApprovalRequest.From(
            confirmation, DateTimeOffset.UtcNow.AddSeconds(ConfirmationTimeoutSeconds));

        // 用 Register 回调置标志判定超时：await 之后直接读 IsCancellationRequested
        // 会把“用户恰在超时瞬间点击拒绝”错记成超时自动拒绝
        var timedOut = false;
        using var timeoutRegistration = timeoutCts.Token.Register(() => timedOut = true);

        var approved = await _dialogService
            .ShowHedgeApprovalAsync(request, timeoutCts.Token)
            .ConfigureAwait(false);

        var label = $"{confirmation.BaseAsset} {confirmation.Kind}";
        if (approved)
        {
            _logger.LogInformation("用户批准对冲开仓: {Label}", label);
        }
        else if (timedOut)
        {
            _logger.LogWarning("对冲开仓确认超时自动拒绝: {Label}", label);
            _notificationService.ShowWarning($"对冲开仓确认超时已自动拒绝：{confirmation.BaseAsset}");
        }
        else
        {
            _logger.LogWarning("对冲开仓确认被拒绝或窗口不可用: {Label}", label);
            _notificationService.ShowWarning($"已拒绝对冲开仓：{confirmation.BaseAsset}");
        }

        return approved;
    }

    public void Dispose()
    {
        _hedgeService.ConfirmationRequested -= OnConfirmationRequestedAsync;
        GC.SuppressFinalize(this);
    }
}
