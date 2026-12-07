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
using Color = System.Windows.Media.Color;
using ColorEnum = LiveCaptionsTranslator.Utils.Color;

namespace LiveCaptionsTranslator;

public partial class OverlayWindow : Window
{
    private const double BaseMinHeight = 135;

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
    private CaptionLocation switchMode = CaptionLocation.TranslationTop;
    private int lastAppliedFontSize = -1;

    public bool IsClickThrough { get; private set; }
    public event Action<bool>? ClickThroughChanged;

    public CaptionVisible OnlyMode
    {
        get => onlyMode;
        set
        {
            var prev = onlyMode;
            onlyMode = value;
            Translator.Setting.OverlayWindow.OnlyMode = value;
            ApplyOnlyMode(prev, value, adjustHeight: IsLoaded);
        }
    }

    public CaptionLocation SwitchMode
    {
        get => switchMode;
        set
        {
            switchMode = value;
            Translator.Setting.OverlayWindow.SwitchMode = value;
            ApplySwitchMode(value);
        }
    }

    public OverlayWindow()
    {
        InitializeComponent();
        DataContext = Translator.Caption;
        Loaded += (_, _) => Translator.Caption.PropertyChanged += TranslatedChanged;
        Unloaded += (_, _) => Translator.Caption.PropertyChanged -= TranslatedChanged;

        var s = Translator.Setting.OverlayWindow;
        onlyMode = s.OnlyMode;
        switchMode = s.SwitchMode;

        ApplyFontBold(s.FontBold);
        ApplyFontStroke();
        OriginalCaption.Foreground = ColorMap[s.FontColor];
        UpdateTranslationColor(ColorMap[s.FontColor]);
        BorderBackground.Background = ColorMap[s.BackgroundColor];
        ApplyFontSize();
        ApplyBackgroundOpacity();
        ApplyOnlyMode(CaptionVisible.Both, onlyMode, adjustHeight: false);
        ApplySwitchMode(switchMode);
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

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!IsClickThrough) ControlPanel.Visibility = Visibility.Visible;
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!IsClickThrough) ControlPanel.Visibility = Visibility.Hidden;
    }

    private static int SignFromTag(object sender) => (sender as FrameworkElement)?.Tag as string == "-1" ? -1 : 1;

    private void FontSize_Click(object sender, RoutedEventArgs e)
    {
        int next = Math.Clamp(
            Translator.Setting.OverlayWindow.FontSize + SignFromTag(sender) * StyleConsts.DELTA_FONT_SIZE,
            StyleConsts.MIN_FONT_SIZE, StyleConsts.MAX_FONT_SIZE);
        if (next != Translator.Setting.OverlayWindow.FontSize)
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
        ApplyBackgroundOpacity();
    }

    private void OnlyModeButton_Click(object sender, RoutedEventArgs e)
    {
        OnlyMode = onlyMode switch
        {
            CaptionVisible.SubtitleOnly => CaptionVisible.Both,
            CaptionVisible.Both => CaptionVisible.TranslationOnly,
            _ => CaptionVisible.SubtitleOnly
        };
    }

    private void SwitchModeButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchMode = SwitchMode == CaptionLocation.TranslationTop
            ? CaptionLocation.SubtitleTop
            : CaptionLocation.TranslationTop;
    }

    private void ClickThrough_Click(object sender, RoutedEventArgs e) => SetClickThrough(true);

    public void SetClickThrough(bool enabled)
    {
        if (IsClickThrough == enabled) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;
        int exStyle = WindowsAPI.GetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE);
        exStyle = enabled ? exStyle | WindowsAPI.WS_EX_TRANSPARENT : exStyle & ~WindowsAPI.WS_EX_TRANSPARENT;
        WindowsAPI.SetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE, exStyle);
        IsClickThrough = enabled;
        ControlPanel.Visibility = enabled ? Visibility.Collapsed : Visibility.Hidden;
        ClickThroughChanged?.Invoke(enabled);
    }

    private void ApplySwitchMode(CaptionLocation mode)
    {
        bool subTop = mode == CaptionLocation.SubtitleTop;
        Grid.SetRow(TranslatedCaptionCard, subTop ? 1 : 0);
        Grid.SetRow(OriginalCaptionCard, subTop ? 0 : 1);
    }

    private void ApplyOnlyMode(CaptionVisible prev, CaptionVisible next, bool adjustHeight)
    {
        int d = StyleConsts.DELTA_OVERLAY_HEIGHT;
        OriginalCaptionCard.Visibility = next == CaptionVisible.TranslationOnly ? Visibility.Collapsed : Visibility.Visible;
        TranslatedCaptionCard.Visibility = next == CaptionVisible.SubtitleOnly ? Visibility.Collapsed : Visibility.Visible;
        MinHeight = next == CaptionVisible.Both ? BaseMinHeight : Math.Max(40, BaseMinHeight - d);

        if (OnlyModeButton.Icon is SymbolIcon icon)
        {
            icon.Symbol = next switch
            {
                CaptionVisible.TranslationOnly => SymbolRegular.PanelTopExpand20,
                CaptionVisible.SubtitleOnly => SymbolRegular.PanelTopContract20,
                _ => SymbolRegular.PanelBottom20
            };
        }

        if (!adjustHeight || prev == next) return;
        bool wasBoth = prev == CaptionVisible.Both;
        bool isBoth = next == CaptionVisible.Both;
        if (wasBoth && !isBoth)
        {
            Height = Math.Max(MinHeight, Height - d);
            if (next == CaptionVisible.TranslationOnly) Top += d;
        }
        else if (!wasBoth && isBoth)
        {
            Height += d;
        }
        else if (prev == CaptionVisible.TranslationOnly && next == CaptionVisible.SubtitleOnly)
        {
            Top -= d;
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
