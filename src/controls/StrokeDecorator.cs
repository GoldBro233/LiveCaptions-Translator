using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace LiveCaptionsTranslator
{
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
            new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
            nameof(StrokeThickness), typeof(double), typeof(StrokeDecorator),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
        public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

        protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
        {
            base.OnVisualChildrenChanged(visualAdded, visualRemoved);
            if (visualRemoved is TextBlock oldTb) SetListeners(oldTb, attach: false);
            if (visualAdded is TextBlock newTb) SetListeners(newTb, attach: true);
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (Child is not TextBlock tb)
            {
                base.OnRender(dc);
                return;
            }

            var runs = tb.Inlines?.OfType<Run>().ToList();
            bool hasInlines = runs is { Count: > 0 };
            string text = hasInlines ? string.Concat(runs!.Select(r => r.Text ?? "")) : tb.Text ?? "";
            var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, tb.FlowDirection, typeface,
                tb.FontSize, tb.Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                TextAlignment = tb.TextAlignment,
                Trimming = tb.TextTrimming,
                MaxTextWidth = tb.ActualWidth > 0 ? tb.ActualWidth : double.MaxValue,
                MaxTextHeight = tb.ActualHeight > 0 ? tb.ActualHeight : double.MaxValue
            };

            if (hasInlines)
            {
                int pos = 0;
                foreach (var run in runs!)
                {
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

            var pen = new Pen(Stroke, StrokeThickness)
            {
                DashCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, pen, ft.BuildGeometry(new Point(0, 0)));
            dc.DrawText(ft, new Point(0, 0));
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

        private void SetListeners(TextBlock tb, bool attach)
        {
            UpdateProps(tb, TextBlockProps, attach);
            if (tb.Inlines != null)
            {
                foreach (var run in tb.Inlines.OfType<Run>())
                    UpdateProps(run, RunProps, attach);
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

        private void OnPropertyChanged(object? sender, EventArgs e) => InvalidateVisual();

        private static T LocalOr<T>(DependencyObject obj, DependencyProperty prop, T fallback) =>
            obj.ReadLocalValue(prop) != DependencyProperty.UnsetValue ? (T)obj.GetValue(prop) : fallback;
    }
}
