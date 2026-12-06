using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using LiveCaptionsTranslator.Utils;

namespace LiveCaptionsTranslator
{
    public partial class CaptionPage : Page
    {
        public const int CARD_HEIGHT = 110;
        public static CaptionPage? Instance { get; private set; }

        public CaptionPage()
        {
            InitializeComponent();
            DataContext = Translator.Caption;
            Instance = this;

            Loaded += (_, _) =>
            {
                AutoHeight();
                if (App.Current.MainWindow is MainWindow mw) mw.CaptionLogButton.Visibility = Visibility.Visible;
            };
            Unloaded += (_, _) =>
            {
                if (App.Current.MainWindow is MainWindow mw) mw.CaptionLogButton.Visibility = Visibility.Collapsed;
            };

            CollapseTranslatedCaption(Translator.Setting.MainWindow.CaptionLogEnabled);
            ApplyFontSizes();
        }

        private async void TextBlock_MouseLeftButtonDown(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBlock tb) return;
            try
            {
                Clipboard.SetText(tb.Text);
                SnackbarHost.Show("Copied.", tb.Text, SnackbarType.Info, 100);
            }
            catch
            {
                SnackbarHost.Show("Copy Failed.", "", SnackbarType.Error, 100);
            }
            await Task.Delay(500);
        }

        private void ApplyFontSizes()
        {
            OriginalCaption.FontSize = Translator.Setting.MainWindow.OriginalFontSize;
            TranslatedCaption.FontSize = Translator.Setting.MainWindow.TranslatedFontSize;
        }

        private void Card_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            int delta = e.Delta > 0 ? StyleConsts.DELTA_FONT_SIZE : -StyleConsts.DELTA_FONT_SIZE;
            var s = Translator.Setting.MainWindow;
            if ((sender as FrameworkElement)?.Tag as string == "Original")
                s.OriginalFontSize = Math.Clamp(s.OriginalFontSize + delta, StyleConsts.MIN_FONT_SIZE, StyleConsts.MAX_FONT_SIZE);
            else
                s.TranslatedFontSize = Math.Clamp(s.TranslatedFontSize + delta, StyleConsts.MIN_FONT_SIZE, StyleConsts.MAX_FONT_SIZE);
            ApplyFontSizes();
            e.Handled = true;
        }

        public void CollapseTranslatedCaption(bool isCollapsed)
        {
            TranslatedCaption_Row.Height = isCollapsed ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            LogCards.Visibility = isCollapsed ? Visibility.Visible : Visibility.Collapsed;
        }

        public void AutoHeight()
        {
            if (App.Current.MainWindow is not MainWindow mw) return;
            int h = Translator.Setting.MainWindow.CaptionLogEnabled
                ? CARD_HEIGHT * (Translator.Setting.DisplaySentences + 1)
                : (int)mw.MinHeight;
            mw.AutoHeightAdjust(minHeight: h, maxHeight: h);
        }
    }
}
