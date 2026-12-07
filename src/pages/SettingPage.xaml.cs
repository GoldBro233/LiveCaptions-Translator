using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator;

public partial class SettingPage : Page
{
    private static SettingWindow? settingWindow;
    private bool isSyncingProfiles;

    public SettingPage()
    {
        InitializeComponent();
        ApplicationThemeManager.ApplySystemTheme();
        DataContext = Translator.Setting;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        LoadAPISetting();
        RefreshProfiles();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        (App.Current.MainWindow as MainWindow)?.AutoHeightAdjust(maxHeight: (int)App.Current.MainWindow.MinHeight);
        SyncLiveCaptionsButtonText();
        RefreshProfiles();
        Translator.Setting.PropertyChanged += Setting_PropertyChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Translator.Setting.PropertyChanged -= Setting_PropertyChanged;
    }

    private void Setting_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(Setting.Configs) or nameof(Setting.ConfigIndices))
            Dispatcher.BeginInvoke(RefreshProfiles);
    }

    private void SyncLiveCaptionsButtonText()
    {
        try
        {
            bool visible = Translator.Window != null && Translator.Window.Current.BoundingRectangle != Rect.Empty;
            ButtonText.Text = visible ? "Hide" : "Show";
        }
        catch
        {
            ButtonText.Text = "Show";
        }
    }

    private void RefreshProfiles()
    {
        isSyncingProfiles = true;
        try
        {
            var list = Translator.Setting.Configs[TranslateAPI.OpenAIApiName];
            var labels = new List<string>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var oai = list[i] as OpenAIConfig;
                string label = !string.IsNullOrWhiteSpace(oai?.ModelName)
                    ? oai.ModelName
                    : Uri.TryCreate(oai?.ApiUrl, UriKind.Absolute, out var uri) ? uri.Host : "Unconfigured";
                labels.Add($"#{i + 1} {label}");
            }
            ProfileBox.ItemsSource = labels;
            int idx = Math.Clamp(Translator.Setting.ConfigIndices[TranslateAPI.OpenAIApiName], 0, Math.Max(0, list.Count - 1));
            ProfileBox.SelectedIndex = idx;
        }
        finally { isSyncingProfiles = false; }
    }

    private void LiveCaptionsButton_click(object sender, RoutedEventArgs e)
    {
        if (Translator.Window == null)
            return;
        try
        {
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
        catch
        {
            ButtonText.Text = "Show";
        }
    }

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (isSyncingProfiles || ProfileBox.SelectedIndex < 0)
            return;
        const string api = TranslateAPI.OpenAIApiName;
        if (Translator.Setting.ConfigIndices[api] == ProfileBox.SelectedIndex)
            return;
        Translator.Setting.ConfigIndices[api] = ProfileBox.SelectedIndex;
        Translator.Setting.OnPropertyChanged(null);
    }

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
        settingWindow.Closed += (_, _) =>
        {
            settingWindow = null;
            Translator.Setting.OnPropertyChanged(nameof(Setting.Configs));
        };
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
        var languages = new List<string>(TranslateAPIConfig.DefaultLanguageCodes);
        string targetLang = Translator.Setting.TargetLanguage;
        if (!string.IsNullOrWhiteSpace(targetLang) && !languages.Contains(targetLang))
            languages.Add(targetLang);

        TargetLangBox.ItemsSource = languages;
        TargetLangBox.SelectedItem = targetLang;
    }
}
