namespace MarketAssistant.Services.Notification;

/// <summary>
/// 通知服务接口。
/// <c>message</c> 的首行是标题，其后的行是正文（次要色、较小字号）；没有换行时整段按标题样式显示。
/// 通知窗口高度随文本自适应，过长部分以省略号截断，需要完整内容的场景应引导用户去对应页面查看。
/// </summary>
public interface INotificationService
{
    /// <summary>
    /// 显示成功消息
    /// </summary>
    void ShowSuccess(string message, int durationMs = 3000);

    /// <summary>
    /// 显示错误消息
    /// </summary>
    void ShowError(string message, int durationMs = 3000);

    /// <summary>
    /// 显示信息消息
    /// </summary>
    void ShowInfo(string message, int durationMs = 3000);

    /// <summary>
    /// 显示警告消息
    /// </summary>
    void ShowWarning(string message, int durationMs = 3000);
}


