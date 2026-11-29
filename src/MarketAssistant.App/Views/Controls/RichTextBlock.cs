using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using MarketAssistant.ViewModels;
using MdaMarkdown = Markdown.Avalonia.Markdown;
using System.ComponentModel;

namespace MarketAssistant.Views.Controls;

/// <summary>
/// 内容格式类型
/// </summary>
public enum ContentFormat
{
    /// <summary>
    /// 纯文本
    /// </summary>
    PlainText,
    /// <summary>
    /// Markdown格式
    /// </summary>
    Markdown
}

/// <summary>
/// 智能富文本控件：自动识别并渲染 Markdown 或纯文本。
///
/// 有意不渲染 HTML：聊天内容来源（模型流式输出、Web 搜索抓取的网页正文、MCP 工具返回的第三方内容）
/// 均不可信，未经消毒的 HTML 交给 WebView 执行会被间接提示注入触发脚本。需要 HTML 时先实现
/// 白名单消毒 + CSP，再补回渲染分支。
/// </summary>
public class RichTextBlock : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<RichTextBlock, string>(nameof(Text), string.Empty);

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private ContentControl? _contentContainer;
    private MdaMarkdown? _markdownEngine;
    private TextBlock? _textBlock;
    private ContentFormat _currentFormat = ContentFormat.PlainText;

    /// <summary>
    /// 流式输出期间 Text 以 token 为粒度高频变化，而 Markdown 全量重解析 + 可视树重建成本高，
    /// 逐 token 渲染会打满 UI 线程导致消息列表抖动；用防抖计时器把渲染合并到稳定间隙
    /// </summary>
    private static readonly TimeSpan RenderDebounceInterval = TimeSpan.FromMilliseconds(120);
    private readonly DispatcherTimer _renderDebounceTimer;
    private string _pendingRenderText = string.Empty;

    /// <summary>
    /// 已把当前渲染器锁定为 Markdown 后不再回退纯文本：
    /// 流式半成品会让格式检测在“文本 ↔ Markdown”间反复翻转，触发 TextBlock 与
    /// Markdown 渲染器整树互换（可见闪烁），Markdown 输出中段回退纯文本毫无收益
    /// </summary>
    private bool _markdownLocked;
    private bool _markdownStyleAdded;

    private static readonly Uri MarkdownStylesUri = new("avares://MarketAssistant/Resources/Styles/MarkdownStyles.axaml");

    /// <summary>
    /// 当前监听状态变化的 DataContext（ChatMessageAdapter）
    /// </summary>
    private INotifyPropertyChanged? _observedAdapter;

    public RichTextBlock()
    {
        InitializeComponent();
        _renderDebounceTimer = new DispatcherTimer(RenderDebounceInterval, DispatcherPriority.Background, OnRenderDebounceTick);
        DataContextChanged += OnDataContextChangedInternal;
    }

    private void OnDataContextChangedInternal(object? sender, EventArgs e)
    {
        if (_observedAdapter is not null)
        {
            _observedAdapter.PropertyChanged -= OnAdapterPropertyChanged;
        }

        _observedAdapter = DataContext as INotifyPropertyChanged;
        if (_observedAdapter is not null)
        {
            _observedAdapter.PropertyChanged += OnAdapterPropertyChanged;
        }
    }

    /// <summary>
    /// 消息进入终态（发送完成/失败）时立即冲刷防抖中的待渲染文本：
    /// 否则最后一波内容会在流结束后延迟一个防抖周期才出现，表现为收尾时文字滞后补齐的闪烁
    /// </summary>
    private void OnAdapterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChatMessageAdapter.Status) || DataContext is not ChatMessageAdapter message)
            return;

        if (message.Status is MessageStatus.Sent or MessageStatus.Failed)
        {
            FlushPendingRender();
        }
    }

    private void InitializeComponent()
    {
        _contentContainer = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        Content = _contentContainer;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextProperty)
        {
            UpdateContent();
        }
    }

    private void UpdateContent()
    {
        // 仅记录待渲染文本，实际渲染延迟到防抖计时器触发，合并流式期间的高频更新
        _pendingRenderText = Text ?? string.Empty;
        if (!_renderDebounceTimer.IsEnabled)
        {
            _renderDebounceTimer.Start();
        }
    }

    /// <summary>
    /// 立即渲染待渲染文本（用于流结束等需要消除防抖尾延迟的时机）
    /// </summary>
    public void FlushPendingRender()
    {
        if (!_renderDebounceTimer.IsEnabled)
            return;

        _renderDebounceTimer.Stop();
        RenderPendingText();
    }

    private void OnRenderDebounceTick(object? sender, EventArgs e)
    {
        _renderDebounceTimer.Stop();
        RenderPendingText();
    }

    private void RenderPendingText()
    {
        var content = _pendingRenderText;
        var isMarkdown = ContentFormatDetector.IsMarkdown(content);

        // 单向锁定：一旦按 Markdown 渲染过，后续流式半成品不再回退纯文本，
        // 避免 TextBlock ↔ Markdown 渲染器整树互换造成的闪烁
        if (isMarkdown)
        {
            _markdownLocked = true;
        }

        // 判定逻辑收敛到 ContentFormatDetector，避免各调用方各持一套正则而产生分歧。
        try
        {
            RenderContent(content, isMarkdown || _markdownLocked);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"富文本渲染错误: {ex.Message}");
            RenderAsPlainText(content);
        }
    }

    /// <summary>
    /// 根据是否为 Markdown 切换渲染器；格式变化时先释放上一套渲染器
    /// </summary>
    private void RenderContent(string content, bool isMarkdown)
    {
        var format = isMarkdown ? ContentFormat.Markdown : ContentFormat.PlainText;
        if (_currentFormat != format || _contentContainer == null)
        {
            _currentFormat = format;
            CleanupCurrentViewer();
        }

        if (isMarkdown)
        {
            RenderAsMarkdown(content);
        }
        else
        {
            RenderAsPlainText(content);
        }
    }

    /// <summary>
    /// 使用Markdown渲染。
    /// 直接用 Markdown 引擎把文本转换成控件树放进 ContentControl，不引入
    /// MarkdownScrollViewer：后者内部自带一层 ScrollViewer，嵌在 ListBox 项里
    /// 既增加测量开销、又干扰外层消息区的滚动；引擎产物复用同一个 ContentControl 承载
    /// </summary>
    private void RenderAsMarkdown(string markdownContent)
    {
        if (_contentContainer == null)
            return;

        if (_markdownEngine is null)
        {
            _markdownEngine = new MdaMarkdown();
            // 用 FluentTheme 样式集而不是 Standard：Standard 把前景/代码块底色写死成
            // Black / DarkBlue / #ffeeeeee / #fffafafa，暗色模式下正文直接变成黑字压深底，
            // 代码块也会闪一块亮白。FluentTheme 版本全部经 DynamicResource 取
            // Fluent 主题资源（如 TextControlForegroundFocused），随主题切换自动重算。
            if (!_markdownStyleAdded)
            {
                Styles.Add(new global::Markdown.Avalonia.StyleCollections.MarkdownStyleFluentTheme());
                // 令牌覆盖层必须排在库样式集之后：同一属性后加入的样式优先
                Styles.Add(new StyleInclude(MarkdownStylesUri) { Source = MarkdownStylesUri });
                _markdownStyleAdded = true;
            }
        }

        // 引擎每次解析产出全新控件树，靠 ContentControl.Content 原子替换，
        // 不存在“先清空再逐步填充”的中间态
        var document = _markdownEngine.Transform(markdownContent);

        // FluentTheme 样式集的每条选择器都限定在 .Markdown_Avalonia_MarkdownViewer 之下，
        // 该类原本由 MarkdownScrollViewer 挂在文档根上；绕开它直接用引擎时必须自己补，
        // 否则标题、列表、引用、表格、代码块的样式全部不生效，整篇渲染成一团平文本
        document.Classes.Add("Markdown_Avalonia_MarkdownViewer");
        _contentContainer.Content = document;
    }

    /// <summary>
    /// 使用纯文本渲染
    /// </summary>
    private void RenderAsPlainText(string textContent)
    {
        if (_textBlock == null)
        {
            _textBlock = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            };
            // 正文走令牌前景色：Markdown 样式集会自己上色，纯文本分支必须同样跟随主题，
            // 否则暗色下会继承到 Fluent 默认的深色前景
            _textBlock[!TextBlock.ForegroundProperty] =
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextPrimaryBrush");
            _textBlock[!TextBlock.FontSizeProperty] =
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BodyFontSize");
            _contentContainer!.Content = _textBlock;
        }

        _textBlock.Text = textContent;
    }

    /// <summary>
    /// 清理当前查看器；下次按需重建
    /// </summary>
    private void CleanupCurrentViewer()
    {
        _markdownEngine = null;
        _textBlock = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_observedAdapter is null && DataContext is INotifyPropertyChanged npc)
        {
            _observedAdapter = npc;
            _observedAdapter.PropertyChanged += OnAdapterPropertyChanged;
        }
        if (_contentContainer?.Content is null && !string.IsNullOrEmpty(Text))
        {
            _pendingRenderText = Text;
            RenderPendingText();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _renderDebounceTimer.Stop();
        if (_observedAdapter is not null)
        {
            _observedAdapter.PropertyChanged -= OnAdapterPropertyChanged;
            _observedAdapter = null;
        }
        base.OnDetachedFromVisualTree(e);
        CleanupCurrentViewer();
    }
}

