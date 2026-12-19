using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform;

namespace MarketAssistant.Views.Windows;

/// <summary>
/// 桌面通知窗口（桌面右下角，Topmost 模式）。窗口高度随文本自适应；
/// 多条通知的堆叠位置由 <see cref="MarketAssistant.Services.Notification.NotificationService"/> 按各自实际高度排布。
/// </summary>
public partial class NotificationWindow : Window
{
    private const int AnimationDuration = 300;
    private const int AnimationSteps = 20;
    private const int DisplayDuration = 5000;
    private const int MinimumDisplayDuration = 3000;
    private const int DurationPerLine = 700;
    private const int MaximumDisplayDuration = 12000;
    private const int HoverPollInterval = 100;

    // 可见文本区约 290 DIP 宽，按 14 / 12 号字混合估算每行字数，仅用于估算阅读时长
    private const int EstimatedCharactersPerLine = 22;

    // 无正文的单段文本最多 6 行；带正文时标题 2 行 + 正文 6 行。超出部分以省略号收尾。
    // 行数上限要容得下带安全提示的多行通知（如「更新文件已下载到…请确认文件来源」），同时避免单条通知占满屏幕
    private const int PlainMessageMaxLines = 6;
    private const int TitleMaxLines = 2;
    private const int BodyMaxLines = 6;

    private const double MarginFromEdge = 16;
    private const double StackGap = 8;
    // 与全站「进行中文案」统一的省略号写法：三个英文句点，不用 U+2026（见 App AGENTS.md）
    private const string Ellipsis = "...";

    // 距工作区底边向上的像素偏移（下方所有通知的高度与间距之和），由 NotificationService 分配
    private int _bottomOffset;
    private string _message = string.Empty;
    private bool _closing;
    private readonly CancellationTokenSource _closeCts = new();

    public NotificationWindow()
    {
        InitializeComponent();

        var closeButton = this.FindControl<Button>("CloseButton");
        if (closeButton != null)
        {
            closeButton.Click += OnCloseButtonClick;
        }
    }

    /// <summary>
    /// 本通知在堆叠中占用的高度（像素，含与上方通知的间距）。高度随文本变化，布局完成前为间距本身。
    /// </summary>
    public int StackedHeight => Screens.Primary is { } screen ? ToPixels(screen, Bounds.Height + StackGap) : 0;

    /// <summary>
    /// 按堆叠偏移改变纵向位置（下方通知关闭或高度变化后，上方通知据此顺次挪位）
    /// </summary>
    public void MoveToBottomOffset(int offsetPixels)
    {
        _bottomOffset = offsetPixels;
        if (Screens.Primary is not { } screen) return;
        Position = new PixelPoint(Position.X, ComputeY(screen));
    }

    /// <summary>
    /// 设置通知消息：首行为标题，其后的行为正文（次要色、小一档）；没有换行时整段按标题样式显示。
    /// </summary>
    public void SetMessage(string message, NotificationType type)
    {
        _message = message;

        var separator = message.IndexOf('\n');
        var title = separator < 0 ? message : message[..separator].TrimEnd();
        var body = separator < 0 ? string.Empty : message[(separator + 1)..].Trim();

        var titleText = this.FindControl<TextBlock>("TitleText")!;
        titleText.Text = title;
        titleText.MaxLines = body.Length == 0 ? PlainMessageMaxLines : TitleMaxLines;

        var bodyText = this.FindControl<TextBlock>("BodyText")!;
        bodyText.Text = body;
        bodyText.MaxLines = BodyMaxLines;
        bodyText.IsVisible = body.Length > 0;

        var (badgeBrushKey, iconKey) = type switch
        {
            NotificationType.Success => ("SuccessBrush", "CheckIcon"),
            NotificationType.Error => ("ErrorBrush", "CloseIcon"),
            NotificationType.Warning => ("WarningBrush", "ExclamationIcon"),
            NotificationType.Info => ("AccentBrush", "InfoMarkIcon"),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        // 动态资源绑定：跟随主题切换，不在代码里写死颜色与几何
        this.FindControl<Border>("StatusBadge")![!Border.BackgroundProperty] = new DynamicResourceExtension(badgeBrushKey);
        this.FindControl<PathIcon>("StatusIcon")![!PathIcon.DataProperty] = new DynamicResourceExtension(iconKey);
    }

    /// <summary>
    /// 显示通知（带动画）。单一关闭路径：点击关闭按钮只取消等待，
    /// 滑出与 Close 统一由本方法收尾，避免双重动画/二次 Close。
    /// </summary>
    public async Task ShowNotificationAsync(int durationMs = DisplayDuration)
    {
        // 先停在屏幕右侧之外显示：窗口借此完成首次布局，高度确定后由堆叠管理器排定纵向位置
        if (Screens.Primary is { } screen)
        {
            Position = new PixelPoint(screen.WorkingArea.Right, ComputeY(screen));
        }

        Show();
        UpdateLayout();
        AppendEllipsisIfTruncated(this.FindControl<TextBlock>("TitleText")!);
        AppendEllipsisIfTruncated(this.FindControl<TextBlock>("BodyText")!);

        try
        {
            await SlideAsync(slideIn: true);

            // 长文本按预计行数延长停留时间，避免用户尚未读完就消失。
            try
            {
                await WaitUntilDismissedAsync(CalculateDisplayDuration(durationMs));
            }
            catch (OperationCanceledException)
            {
                // 用户点击了关闭按钮：跳过剩余等待，由下方统一滑出
            }
        }
        finally
        {
            _closing = true;
            await SlideAsync(slideIn: false);
            Close();
            _closeCts.Dispose();
        }
    }

    /// <summary>
    /// Avalonia 的 TextTrimming 只有在最后一行装不下时才画省略号；行数上限处恰好断在词边界时会被无声截断。
    /// 首次布局后检查：文本被行数上限截断，就改写为「可见部分 + ...」，保证截断一定有提示。
    /// </summary>
    private static void AppendEllipsisIfTruncated(TextBlock block)
    {
        var text = block.Text ?? string.Empty;
        if (text.Length == 0 || VisibleLength(block) >= text.Length)
        {
            return;
        }

        // 补上省略号后若把最后一行挤出行数上限，就再少留一个字，直到整段（含省略号）都能显示
        var visible = text[..VisibleLength(block)].TrimEnd();
        while (true)
        {
            block.Text = visible + Ellipsis;
            block.Measure(new Size(block.Bounds.Width, double.PositiveInfinity));
            if (visible.Length == 0 || VisibleLength(block) >= block.Text.Length)
            {
                return;
            }

            visible = visible[..^1];
        }
    }

    private static int VisibleLength(TextBlock block) => block.TextLayout.TextLines.Sum(line => line.Length);

    /// <summary>
    /// 计时停留；鼠标停在通知上时暂停计时，便于读完被截断前的内容。
    /// </summary>
    private async Task WaitUntilDismissedAsync(int durationMs)
    {
        for (var remaining = durationMs; remaining > 0;)
        {
            await Task.Delay(HoverPollInterval, _closeCts.Token);
            if (!IsPointerOver)
            {
                remaining -= HoverPollInterval;
            }
        }
    }

    private int CalculateDisplayDuration(int requestedDuration)
    {
        var estimatedLines = Math.Clamp(
            (int)Math.Ceiling(_message.Length / (double)EstimatedCharactersPerLine),
            1,
            TitleMaxLines + BodyMaxLines);
        var contentDuration = estimatedLines * DurationPerLine;
        var displayDuration = Math.Max(MinimumDisplayDuration, Math.Max(requestedDuration, contentDuration));
        return Math.Min(MaximumDisplayDuration, displayDuration);
    }

    /// <summary>
    /// 水平滑入 / 滑出动画；纵向位置每一步都按最新堆叠偏移与窗口高度重算，滑动途中下方通知关闭也不会错位。
    /// </summary>
    private async Task SlideAsync(bool slideIn)
    {
        if (Screens.Primary is not { } screen) return;

        var hiddenX = screen.WorkingArea.Right;
        var shownX = hiddenX - ToPixels(screen, Width + MarginFromEdge);
        var (startX, endX) = slideIn ? (hiddenX, shownX) : (shownX, hiddenX);
        var stepDuration = AnimationDuration / AnimationSteps;

        for (var step = 0; step <= AnimationSteps; step++)
        {
            var progress = (double)step / AnimationSteps;
            var easedProgress = slideIn ? EaseOutCubic(progress) : EaseInCubic(progress);
            var currentX = startX + (endX - startX) * easedProgress;

            Position = new PixelPoint((int)currentX, ComputeY(screen));
            await Task.Delay(stepDuration);
        }
    }

    // Position 与 WorkingArea 都是物理像素，Width / Bounds 是设备无关单位，必须经屏幕缩放换算后再相加
    private int ComputeY(Screen screen) =>
        screen.WorkingArea.Bottom - ToPixels(screen, Bounds.Height + MarginFromEdge) - _bottomOffset;

    private static int ToPixels(Screen screen, double deviceIndependentUnits) =>
        (int)Math.Ceiling(deviceIndependentUnits * screen.Scaling);

    /// <summary>
    /// 缓动函数
    /// </summary>
    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private static double EaseInCubic(double t) => t * t * t;

    /// <summary>
    /// 关闭按钮点击事件：只取消显示等待，滑出与 Close 由 <see cref="ShowNotificationAsync"/> 统一收尾
    /// </summary>
    private void OnCloseButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_closing) return;
        _closing = true;
        _closeCts.Cancel();
    }
}

/// <summary>
/// 通知类型
/// </summary>
public enum NotificationType
{
    Success,
    Error,
    Warning,
    Info
}

