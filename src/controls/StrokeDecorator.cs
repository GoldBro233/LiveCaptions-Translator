using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace LiveCaptionsTranslator;

public class StrokeDecorator : Decorator
{
    private static readonly DependencyProperty[] TextBlockProps =
    [
        TextBlock.TextProperty, TextBlock.FontSizeProperty, TextBlock.FontWeightProperty,
        TextBlock.FontStyleProperty, TextBlock.FontFamilyProperty, TextBlock.FontStretchProperty,
        TextBlock.ForegroundProperty, TextBlock.TextAlignmentProperty, TextBlock.TextTrimmingProperty,
        TextBlock.TextWrappingProperty
    ];

    private static readonly DependencyProperty[] RunProps =
    [
        Run.TextProperty, Run.ForegroundProperty, Run.FontSizeProperty, Run.FontWeightProperty,
        Run.FontStyleProperty, Run.FontFamilyProperty, Run.FontStretchProperty, Run.TextDecorationsProperty
    ];

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(StrokeDecorator),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender, OnStrokeChanged));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(StrokeDecorator),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, OnStrokeChanged));

    private readonly HashSet<Run> attachedRuns = new();
    private TextBlock? attachedTextBlock;
    private Pen? cachedPen;
    private FormattedText? cachedText;
    private Geometry? cachedGeometry;
    private double cachedWidth = -1, cachedHeight = -1;

    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    public StrokeDecorator()
    {
        Loaded += (_, _) =>
        {
            if (Child is TextBlock tb)
            {
                EnsureListeners(tb);
                InvalidateCache();
                InvalidateVisual();
            }
        };
        Unloaded += (_, _) => DetachListeners();
    }

    private static void OnStrokeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var sd = (StrokeDecorator)d;
        sd.cachedPen = null;
        sd.cachedGeometry = null;
    }

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        if (visualRemoved is TextBlock) DetachListeners();
        if (visualAdded is TextBlock newTb) EnsureListeners(newTb);
        InvalidateCache();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Child is not TextBlock tb)
        {
            base.OnRender(dc);
            return;
        }

        if (EnsureRunListeners(tb))
            InvalidateCache();

        double maxW = tb.ActualWidth > 0 ? tb.ActualWidth : double.MaxValue;
        double maxH = tb.ActualHeight > 0 ? tb.ActualHeight : double.MaxValue;
        if (cachedText == null || cachedWidth != maxW || cachedHeight != maxH)
        {
            cachedText = BuildFormattedText(tb, maxW, maxH);
            cachedGeometry = null;
            cachedWidth = maxW;
            cachedHeight = maxH;
        }

        double thickness = StrokeThickness;
        if (thickness > 0)
        {
            if (cachedPen == null)
            {
                var pen = new Pen(Stroke, thickness)
                {
                    DashCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round
                };
                if (pen.CanFreeze) pen.Freeze();
                cachedPen = pen;
            }
            cachedGeometry ??= cachedText.BuildGeometry(default);
            dc.DrawGeometry(null, cachedPen, cachedGeometry);
        }
        dc.DrawText(cachedText, default);
    }

    private FormattedText BuildFormattedText(TextBlock tb, double maxW, double maxH)
    {
        bool hasInlines = tb.Inlines is { Count: > 0 };
        string text = hasInlines ? string.Concat(tb.Inlines.OfType<Run>().Select(r => r.Text ?? "")) : tb.Text ?? "";
        var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, tb.FlowDirection, typeface,
            tb.FontSize, tb.Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            TextAlignment = tb.TextAlignment,
            Trimming = tb.TextTrimming,
            MaxTextWidth = maxW,
            MaxTextHeight = maxH
        };

        if (hasInlines)
        {
            int pos = 0;
            foreach (var inline in tb.Inlines)
            {
                if (inline is not Run run) continue;
                int len = (run.Text ?? "").Length;
                if (len == 0) continue;
                ft.SetFontFamily(run.FontFamily ?? tb.FontFamily, pos, len);
                ft.SetFontSize(LocalOr(run, Run.FontSizeProperty, tb.FontSize), pos, len);
                ft.SetFontWeight(LocalOr(run, Run.FontWeightProperty, tb.FontWeight), pos, len);
                ft.SetFontStyle(LocalOr(run, Run.FontStyleProperty, tb.FontStyle), pos, len);
                ft.SetFontStretch(LocalOr(run, Run.FontStretchProperty, tb.FontStretch), pos, len);
                ft.SetForegroundBrush(run.Foreground ?? tb.Foreground, pos, len);
                pos += len;
            }
        }
        else if (tb.TextWrapping == TextWrapping.NoWrap)
            ft.MaxLineCount = 1;

        return ft;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return base.MeasureOverride(constraint);
        Child.Measure(constraint);
        return Child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child != null)
        {
            Child.Opacity = 0;
            Child.Arrange(new Rect(arrangeSize));
        }
        return arrangeSize;
    }

    private void EnsureListeners(TextBlock tb)
    {
        if (!ReferenceEquals(attachedTextBlock, tb))
        {
            DetachListeners();
            attachedTextBlock = tb;
            UpdateProps(tb, TextBlockProps, attach: true);
        }
        EnsureRunListeners(tb);
    }

    private bool EnsureRunListeners(TextBlock tb)
    {
        if (tb.Inlines == null) return false;
        bool added = false;
        foreach (var inline in tb.Inlines)
        {
            if (inline is Run run && attachedRuns.Add(run))
            {
                UpdateProps(run, RunProps, attach: true);
                added = true;
            }
        }
        return added;
    }

    private void DetachListeners()
    {
        if (attachedTextBlock != null)
        {
            UpdateProps(attachedTextBlock, TextBlockProps, attach: false);
            attachedTextBlock = null;
        }
        if (attachedRuns.Count > 0)
        {
            foreach (var run in attachedRuns)
                UpdateProps(run, RunProps, attach: false);
            attachedRuns.Clear();
        }
    }

    private void UpdateProps(DependencyObject obj, DependencyProperty[] props, bool attach)
    {
        var type = obj.GetType();
        foreach (var prop in props)
        {
            var d = DependencyPropertyDescriptor.FromProperty(prop, type);
            if (attach) d?.AddValueChanged(obj, OnPropertyChanged);
            else d?.RemoveValueChanged(obj, OnPropertyChanged);
        }
    }

    private void InvalidateCache()
    {
        cachedText = null;
        cachedGeometry = null;
    }

    private void OnPropertyChanged(object? sender, EventArgs e)
    {
        InvalidateCache();
        InvalidateVisual();
    }

    private static T LocalOr<T>(DependencyObject obj, DependencyProperty prop, T fallback) =>
        obj.ReadLocalValue(prop) != DependencyProperty.UnsetValue ? (T)obj.GetValue(prop) : fallback;
}
