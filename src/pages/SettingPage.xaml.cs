using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    public partial class SettingPage : Page
    {
        private static SettingWindow? settingWindow;

        public SettingPage()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();
            DataContext = Translator.Setting;

            Loaded += (_, _) =>
            {
                (App.Current.MainWindow as MainWindow)?.AutoHeightAdjust(maxHeight: (int)App.Current.MainWindow.MinHeight);
                if (Translator.FirstUseFlag)
                    ButtonText.Text = "Hide";
            };

            TranslateAPIBox.ItemsSource = Translator.Setting.Configs.Keys;
            TranslateAPIBox.SelectedIndex = 0;
            LoadAPISetting();
        }

        private void LiveCaptionsButton_click(object sender, RoutedEventArgs e)
        {
            if (Translator.Window == null)
                return;
            if (Translator.Window.Current.BoundingRectangle == Rect.Empty)
            {
                LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);
                ButtonText.Text = "Hide";
            }
            else
            {
                LiveCaptionsHandler.HideLiveCaptions(Translator.Window);
                ButtonText.Text = "Show";
            }
        }

        private void TranslateAPIBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadAPISetting();

        private void TargetLangBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TargetLangBox.SelectedItem?.ToString() is { } lang)
                Translator.Setting.TargetLanguage = lang;
        }

        private void TargetLangBox_LostFocus(object sender, RoutedEventArgs e) =>
            Translator.Setting.TargetLanguage = TargetLangBox.Text;

        private void APISettingButton_click(object sender, RoutedEventArgs e)
        {
            if (settingWindow is { IsLoaded: true })
            {
                settingWindow.Activate();
                return;
            }
            settingWindow = new SettingWindow();
            settingWindow.Closed += (_, _) => settingWindow = null;
            settingWindow.Show();
        }

        private void Contexts_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (Translator.Setting.DisplaySentences > Translator.Setting.NumContexts)
                Translator.Setting.DisplaySentences = Translator.Setting.NumContexts;
        }

        private void DisplaySentences_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (Translator.Setting.DisplaySentences > Translator.Setting.NumContexts)
                Translator.Setting.NumContexts = Translator.Setting.DisplaySentences;
            Translator.Caption.OnPropertyChanged("DisplayLogCards");
            Translator.Caption.OnPropertyChanged("OverlayPreviousTranslation");
        }

        private void Info_MouseEnter(object sender, MouseEventArgs e) => FindFlyout(sender)?.Show();
        private void Info_MouseLeave(object sender, MouseEventArgs e) => FindFlyout(sender)?.Hide();

        private Flyout? FindFlyout(object sender) =>
            (sender as FrameworkElement)?.Tag is string name ? FindName(name) as Flyout : null;

        public void LoadAPISetting()
        {
            Type? configType = Translator.Setting[Translator.Setting.ApiName].GetType();
            PropertyInfo? prop = null;
            while (configType != null && (prop = configType.GetProperty("SupportedLanguages", BindingFlags.Public | BindingFlags.Static)) == null)
                configType = configType.BaseType;

            var supported = prop?.GetValue(null) as Dictionary<string, string> ?? TranslateAPIConfig.SupportedLanguages;
            TargetLangBox.ItemsSource = supported.Keys;

            string targetLang = Translator.Setting.TargetLanguage;
            supported.TryAdd(targetLang, targetLang);
            TargetLangBox.SelectedItem = targetLang;
        }
    }
}
