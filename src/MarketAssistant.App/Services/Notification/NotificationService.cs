using MarketAssistant.Views.Windows;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Notification;

/// <summary>
/// Avalonia 平台的通知服务实现（桌面右下角通知，多通知按各自实际高度向上堆叠）。
/// 同屏最多 <see cref="MaxVisibleNotifications"/> 条，告警突发时超出的先排队，有通知关闭后按先后顺序依次弹出。
/// 约定：<c>message</c> 的首行为标题，其后的行为正文；没有换行时整段按标题样式显示，过长部分以省略号截断。
/// </summary>
public class NotificationService(ILogger<NotificationService> logger) : INotificationService
{
    private const int DefaultDuration = 5000;

    // 同屏上限：一次突发十几条告警时，不让堆叠越过屏幕顶端；被挡住的内容在告警中心里仍完整保留
    private const int MaxVisibleNotifications = 4;

    private readonly ILogger<NotificationService> _logger = logger;

    // 在屏通知列表（仅 UI 线程访问）：索引 0 在最下方，越往后越靠上
    private readonly List<NotificationWindow> _activeNotifications = [];

    // 同屏已满时排队等候的通知（仅 UI 线程访问），先到先弹
    private readonly Queue<(string Message, NotificationType Type, int DurationMs)> _pendingNotifications = new();

    public void ShowSuccess(string message, int durationMs = DefaultDuration)
    {
        ShowNotification(message, NotificationType.Success, durationMs);
    }

    public void ShowError(string message, int durationMs = DefaultDuration)
    {
        ShowNotification(message, NotificationType.Error, durationMs);
    }

    public void ShowInfo(string message, int durationMs = DefaultDuration)
    {
        ShowNotification(message, NotificationType.Info, durationMs);
    }

    public void ShowWarning(string message, int durationMs = DefaultDuration)
    {
        ShowNotification(message, NotificationType.Warning, durationMs);
    }

    /// <summary>
    /// 显示通知（桌面右下角）。连续通知按各自实际高度向上堆叠，关闭后上方通知顺次下移，
    /// 长短通知混排也不会相互遮挡或留出空隙；同屏已满时先排队。
    /// </summary>
    private void ShowNotification(string message, NotificationType type, int durationMs)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _pendingNotifications.Enqueue((message, type, durationMs));
            ShowPendingNotifications();
        });
    }

    /// <summary>同屏还有空位就按先后顺序弹出排队的通知；单条创建失败只记日志，不挡住后面的。</summary>
    private void ShowPendingNotifications()
    {
        while (_activeNotifications.Count < MaxVisibleNotifications
               && _pendingNotifications.TryDequeue(out var next))
        {
            _ = DisplayAsync(next.Message, next.Type, next.DurationMs);
        }
    }

    private async Task DisplayAsync(string message, NotificationType type, int durationMs)
    {
        try
        {
            var notification = new NotificationWindow();
            notification.SetMessage(message, type);
            // 窗口高度随文本变化：首次布局完成或之后任何尺寸变化，都按最新高度重排整叠
            notification.SizeChanged += (_, _) => RepositionStack();
            _activeNotifications.Add(notification);
            RepositionStack();

            try
            {
                await notification.ShowNotificationAsync(durationMs);
            }
            finally
            {
                _activeNotifications.Remove(notification);
                RepositionStack();
                ShowPendingNotifications();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "显示桌面通知失败");
        }
    }

    private void RepositionStack()
    {
        var bottomOffset = 0;
        foreach (var notification in _activeNotifications)
        {
            notification.MoveToBottomOffset(bottomOffset);
            bottomOffset += notification.StackedHeight;
        }
    }
}
