using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.Utils;
using Button = Wpf.Ui.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorEnum = LiveCaptionsTranslator.Utils.Color;

namespace LiveCaptionsTranslator
{
    public partial class OverlayWindow : Window
    {
        private static readonly Dictionary<ColorEnum, SolidColorBrush> ColorMap = new()
        {
            [ColorEnum.White] = Brushes.White,
            [ColorEnum.Yellow] = Brushes.Yellow,
            [ColorEnum.LimeGreen] = Brushes.LimeGreen,
            [ColorEnum.Aqua] = Brushes.Aqua,
            [ColorEnum.Blue] = Brushes.Blue,
            [ColorEnum.DeepPink] = Brushes.DeepPink,
            [ColorEnum.Red] = Brushes.Red,
            [ColorEnum.Black] = Brushes.Black,
        };

        private CaptionVisible onlyMode = CaptionVisible.Both;
        private int lastAppliedFontSize = -1;

        public CaptionVisible OnlyMode { get => onlyMode; set { onlyMode = value; ResizeForOnlyMode(); } }
        public CaptionLocation SwitchMode { get; set; } = CaptionLocation.TranslationTop;

        public OverlayWindow()
        {
            InitializeComponent();
            DataContext = Translator.Caption;
            Loaded += (_, _) => Translator.Caption.PropertyChanged += TranslatedChanged;
            Unloaded += (_, _) => Translator.Caption.PropertyChanged -= TranslatedChanged;

            var s = Translator.Setting.OverlayWindow;
            ApplyFontBold(s.FontBold);
            ApplyFontStroke();
            OriginalCaption.Foreground = ColorMap[s.FontColor];
            UpdateTranslationColor(ColorMap[s.FontColor]);
            BorderBackground.Background = ColorMap[s.BackgroundColor];
            BorderBackground.Opacity = s.Opacity;
            ApplyFontSize();
            ApplyBackgroundOpacity();
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        }

        private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? "";
            if (tag.Contains('T') && Height - e.VerticalChange >= MinHeight) { Top += e.VerticalChange; Height -= e.VerticalChange; }
            if (tag.Contains('B') && Height + e.VerticalChange >= MinHeight) Height += e.VerticalChange;
            if (tag.Contains('L') && Width - e.HorizontalChange >= MinWidth) { Left += e.HorizontalChange; Width -= e.HorizontalChange; }
            if (tag.Contains('R') && Width + e.HorizontalChange >= MinWidth) Width += e.HorizontalChange;
        }

        private void TranslatedChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (lastAppliedFontSize != Translator.Setting.OverlayWindow.FontSize)
                ApplyFontSize();
        }

        private void Window_MouseEnter(object sender, MouseEventArgs e) => ControlPanel.Visibility = Visibility.Visible;
        private void Window_MouseLeave(object sender, MouseEventArgs e) => ControlPanel.Visibility = Visibility.Hidden;

        private static int SignFromTag(object sender) => (sender as FrameworkElement)?.Tag as string == "-1" ? -1 : 1;

        private void FontSize_Click(object sender, RoutedEventArgs e)
        {
            int next = Translator.Setting.OverlayWindow.FontSize + SignFromTag(sender) * StyleConsts.DELTA_FONT_SIZE;
            if (next > StyleConsts.MIN_FONT_SIZE && next < StyleConsts.MAX_FONT_SIZE)
            {
                Translator.Setting.OverlayWindow.FontSize = next;
                ApplyFontSize();
            }
        }

        private void FontStroke_Click(object sender, RoutedEventArgs e)
        {
            double next = Translator.Setting.OverlayWindow.FontStroke + SignFromTag(sender) * StyleConsts.DELTA_STROKE;
            if (next >= StyleConsts.MIN_STROKE && next <= StyleConsts.MAX_STROKE)
            {
                Translator.Setting.OverlayWindow.FontStroke = next;
                ApplyFontStroke();
            }
        }

        private void FontBold_Click(object sender, RoutedEventArgs e)
        {
            var next = Translator.Setting.OverlayWindow.FontBold + 1;
            Translator.Setting.OverlayWindow.FontBold = next > Utils.FontBold.Both ? Utils.FontBold.None : next;
            ApplyFontBold(Translator.Setting.OverlayWindow.FontBold);
        }

        private void ApplyFontBold(Utils.FontBold mode)
        {
            OriginalCaption.FontWeight = mode is Utils.FontBold.SubtitleOnly or Utils.FontBold.Both ? FontWeights.Bold : FontWeights.Regular;
            TranslatedCaption.FontWeight = mode is Utils.FontBold.TranslationOnly or Utils.FontBold.Both ? FontWeights.Bold : FontWeights.Regular;
        }

        private void FontColorCycle_Click(object sender, RoutedEventArgs e)
        {
            var next = Translator.Setting.OverlayWindow.FontColor + 1;
            Translator.Setting.OverlayWindow.FontColor = next > ColorEnum.Black ? ColorEnum.White : next;
            var brush = ColorMap[Translator.Setting.OverlayWindow.FontColor];
            OriginalCaption.Foreground = TranslatedCaption.Foreground = brush;
            UpdateTranslationColor(brush);
        }

        private void Opacity_Click(object sender, RoutedEventArgs e)
        {
            int next = Translator.Setting.OverlayWindow.Opacity + SignFromTag(sender) * StyleConsts.DELTA_OPACITY;
            Translator.Setting.OverlayWindow.Opacity = Math.Clamp(next, StyleConsts.MIN_OPACITY, StyleConsts.MAX_OPACITY);
            ApplyBackgroundOpacity();
        }

        private void BackgroundColorCycle_Click(object sender, RoutedEventArgs e)
        {
            var next = Translator.Setting.OverlayWindow.BackgroundColor + 1;
            Translator.Setting.OverlayWindow.BackgroundColor = next > ColorEnum.Black ? ColorEnum.White : next;
            BorderBackground.Background = ColorMap[Translator.Setting.OverlayWindow.BackgroundColor];
            BorderBackground.Opacity = Translator.Setting.OverlayWindow.Opacity;
            ApplyBackgroundOpacity();
        }

        private void OnlyModeButton_Click(object sender, RoutedEventArgs e)
        {
            var (nextMode, symbol) = onlyMode switch
            {
                CaptionVisible.SubtitleOnly => (CaptionVisible.Both, SymbolRegular.PanelBottom20),
                CaptionVisible.Both => (CaptionVisible.TranslationOnly, SymbolRegular.PanelTopExpand20),
                _ => (CaptionVisible.SubtitleOnly, SymbolRegular.PanelTopContract20)
            };
            if ((sender as Button)?.Icon is SymbolIcon icon)
                icon.Symbol = symbol;
            OnlyMode = nextMode;
        }

        private void SwitchModeButton_Click(object sender, RoutedEventArgs e)
        {
            bool subTop = SwitchMode == CaptionLocation.TranslationTop;
            Grid.SetRow(TranslatedCaptionCard, subTop ? 1 : 0);
            Grid.SetRow(OriginalCaptionCard, subTop ? 0 : 1);
            SwitchMode = subTop ? CaptionLocation.SubtitleTop : CaptionLocation.TranslationTop;
        }

        private void ClickThrough_Click(object sender, RoutedEventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowsAPI.SetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE,
                WindowsAPI.GetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE) | WindowsAPI.WS_EX_TRANSPARENT);
            ControlPanel.Visibility = Visibility.Collapsed;
        }

        public void ResizeForOnlyMode()
        {
            int d = StyleConsts.DELTA_OVERLAY_HEIGHT;
            if (onlyMode == CaptionVisible.TranslationOnly)
            {
                OriginalCaptionCard.Visibility = Visibility.Collapsed;
                MinHeight -= d; Height -= d; Top += d;
            }
            else if (onlyMode == CaptionVisible.SubtitleOnly)
            {
                OriginalCaptionCard.Visibility = Visibility.Visible;
                TranslatedCaptionCard.Visibility = Visibility.Collapsed;
                Top -= d;
            }
            else
            {
                TranslatedCaptionCard.Visibility = Visibility.Visible;
                Height += d; MinHeight += d;
            }
        }

        public void ApplyFontSize()
        {
            int target = Translator.Setting.OverlayWindow.FontSize;
            lastAppliedFontSize = target;
            Dispatcher.BeginInvoke(() =>
            {
                OriginalCaption.FontSize = target;
                TranslatedCaption.FontSize = (int)(OriginalCaption.FontSize * 1.25);
            }, DispatcherPriority.Background);
        }

        public void ApplyFontStroke() =>
            OriginalCaptionDecorator.StrokeThickness = TranslatedCaptionDecorator.StrokeThickness = Translator.Setting.OverlayWindow.FontStroke;

        public void ApplyBackgroundOpacity()
        {
            Color c = ((SolidColorBrush)BorderBackground.Background).Color;
            BorderBackground.Background = new SolidColorBrush(Color.FromArgb((byte)Translator.Setting.OverlayWindow.Opacity, c.R, c.G, c.B));
        }

        private void UpdateTranslationColor(SolidColorBrush brush)
        {
            var c = brush.Color;
            double target = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 127 ? 0 : 255;
            NoticePrefixRun.Foreground = PreviousTranslationRun.Foreground = brush;
            CurrentTranslationRun.Foreground = new SolidColorBrush(Color.FromRgb(
                (byte)Math.Clamp(c.R + (target - c.R) * 0.3, 0, 255),
                (byte)Math.Clamp(c.G + (target - c.G) * 0.4, 0, 255),
                (byte)Math.Clamp(c.B + (target - c.B) * 0.3, 0, 255)));
        }
    }
}
