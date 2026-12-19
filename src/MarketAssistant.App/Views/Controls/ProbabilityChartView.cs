using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System.Globalization;

namespace MarketAssistant.Views.Controls;

/// <summary>
/// 概率历史折线图：自绘 Y 轴刻度、水平网格线与折线。
/// 概率序列的绝对水平由 Y 轴刻度表达，避免"看着剧烈波动其实是 0.5 个百分点"的误读。
/// </summary>
public sealed class ProbabilityChartView : Control
{
    public static readonly StyledProperty<IReadOnlyList<decimal>?> ValuesProperty =
        AvaloniaProperty.Register<ProbabilityChartView, IReadOnlyList<decimal>?>(nameof(Values));

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<ProbabilityChartView, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<ProbabilityChartView, IBrush?>(nameof(GridBrush));

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<ProbabilityChartView, IBrush?>(nameof(LabelBrush));

    /// <summary>刻度文字字号，取全局 Caption 档。</summary>
    public static readonly StyledProperty<double> LabelFontSizeProperty =
        AvaloniaProperty.Register<ProbabilityChartView, double>(nameof(LabelFontSize), 12);

    /// <summary>刻度文字字体族，数值用等宽档。</summary>
    public static readonly StyledProperty<FontFamily> LabelFontFamilyProperty =
        AvaloniaProperty.Register<ProbabilityChartView, FontFamily>(nameof(LabelFontFamily), FontFamily.Default);

    public IReadOnlyList<decimal>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? LabelBrush
    {
        get => GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public double LabelFontSize
    {
        get => GetValue(LabelFontSizeProperty);
        set => SetValue(LabelFontSizeProperty, value);
    }

    public FontFamily LabelFontFamily
    {
        get => GetValue(LabelFontFamilyProperty);
        set => SetValue(LabelFontFamilyProperty, value);
    }

    /// <summary>Y 轴刻度之间的留白，让折线不贴边。</summary>
    private const double PlotPadding = 8;

    static ProbabilityChartView()
    {
        AffectsRender<ProbabilityChartView>(
            ValuesProperty,
            LineBrushProperty,
            GridBrushProperty,
            LabelBrushProperty,
            LabelFontSizeProperty,
            LabelFontFamilyProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var values = Values;
        if (values is not { Count: > 1 } || LineBrush is null || GridBrush is null || LabelBrush is null)
            return;

        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var typeface = new Typeface(LabelFontFamily);
        var maxLabel = CreateText(FormatProbability(values.Max()), typeface);
        var labelWidth = maxLabel.Width + PlotPadding;

        var plotLeft = labelWidth;
        var plotWidth = bounds.Width - plotLeft;
        if (plotWidth <= 0)
            return;

        var min = values.Min();
        var max = values.Max();
        var range = max - min;
        var (axisMin, axisMax) = range == 0
            ? (min - 0.01m, max + 0.01m)
            : (min, max);
        var axisRange = axisMax - axisMin;

        var top = PlotPadding;
        var plotHeight = bounds.Height - PlotPadding * 2;
        if (plotHeight <= 0)
            return;

        var gridPen = new Pen(GridBrush, 1);
        for (var step = 0; step <= 2; step++)
        {
            var ratio = step / 2.0;
            var y = top + plotHeight * ratio;
            context.DrawLine(gridPen, new Point(plotLeft, y), new Point(bounds.Width, y));

            var value = axisMax - axisRange * (decimal)ratio;
            var label = CreateText(FormatProbability(value), typeface);
            context.DrawText(label, new Point(0, y - label.Height / 2));
        }

        var linePen = new Pen(LineBrush, 2);
        Point? previous = null;
        for (var index = 0; index < values.Count; index++)
        {
            var x = plotLeft + plotWidth * index / (values.Count - 1);
            var y = top + plotHeight * (1 - (double)((values[index] - axisMin) / axisRange));
            var point = new Point(x, y);
            if (previous is { } from)
                context.DrawLine(linePen, from, point);
            previous = point;
        }

        if (previous is { } last)
            context.DrawEllipse(LineBrush, null, last, 3, 3);
    }

    private FormattedText CreateText(string text, Typeface typeface) => new(
        text,
        CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight,
        typeface,
        LabelFontSize,
        LabelBrush!);

    private static string FormatProbability(decimal value) =>
        (value * 100).ToString("0.##", CultureInfo.CurrentCulture) + "%";
}
