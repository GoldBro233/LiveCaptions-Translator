using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator;

public partial class SettingWindow : FluentWindow
{
    private const string Api = TranslateAPI.OpenAIApiName;
    private bool isSyncingPassword;
    private CancellationTokenSource? actionCts;

    public SettingWindow()
    {
        InitializeComponent();
        ApplicationThemeManager.ApplySystemTheme();
        DataContext = Translator.Setting;

        Loaded += (_, _) =>
        {
            SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            UpdateIndex();
            SyncPasswordBox();
        };
        Closed += (_, _) =>
        {
            actionCts?.Cancel();
            actionCts?.Dispose();
        };
    }

    private void PrevConfig_Click(object sender, RoutedEventArgs e) =>
        SwitchConfig(Translator.Setting.ConfigIndices[Api] - 1);

    private void NextConfig_Click(object sender, RoutedEventArgs e) =>
        SwitchConfig(Translator.Setting.ConfigIndices[Api] + 1);

    private void AddConfig_Click(object sender, RoutedEventArgs e)
    {
        var list = Translator.Setting.Configs[Api];
        int next = Translator.Setting.ConfigIndices[Api] + 1;
        var cfg = new OpenAIConfig { Owner = Translator.Setting };
        list.Insert(next, cfg);
        SwitchConfig(next);
        Translator.Setting.OnPropertyChanged(nameof(Setting.Configs));
    }

    private void DeleteConfig_Click(object sender, RoutedEventArgs e)
    {
        var list = Translator.Setting.Configs[Api];
        int idx = Translator.Setting.ConfigIndices[Api];
        if (list.Count <= 1)
        {
            DeleteFlyout.Show();
            return;
        }
        list.RemoveAt(idx);
        SwitchConfig(Math.Clamp(idx, 0, list.Count - 1));
        Translator.Setting.OnPropertyChanged(nameof(Setting.Configs));
    }

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (isSyncingPassword) return;
        string pwd = ApiKeyBox.Password;
        if (!string.Equals(Translator.Setting.ActiveOpenAIConfig.ApiKey, pwd, StringComparison.Ordinal))
            Translator.Setting.ActiveOpenAIConfig.ApiKey = pwd;
    }

    private void ApiUrlInfo_MouseEnter(object sender, MouseEventArgs e) => ApiUrlInfoFlyout.Show();
    private void ApiUrlInfo_MouseLeave(object sender, MouseEventArgs e) => ApiUrlInfoFlyout.Hide();

    private async void LoadModels_Click(object sender, RoutedEventArgs e)
    {
        var cfg = Translator.Setting.ActiveOpenAIConfig;
        if (string.IsNullOrWhiteSpace(cfg.ApiUrl))
        {
            SetStatus("Please set the API Base URL first.", isError: true);
            return;
        }

        var ct = ResetActionCts();
        LoadModelsButton.IsEnabled = false;
        SetStatus("Loading models...", isError: false, neutral: true);
        try
        {
            var models = await TranslateAPI.FetchModelsAsync(cfg.ApiUrl, cfg.ApiKey, ct);
            if (models.Count > 0)
            {
                string current = cfg.ModelName;
                ModelComboBox.ItemsSource = models;
                ModelComboBox.Text = current;
                SetStatus($"Loaded {models.Count} model(s).", isError: false);
            }
            else
            {
                SetStatus("No models returned. Check URL, API key, or enter model name manually.", isError: true);
            }
        }
        catch (OperationCanceledException) { }
        finally { LoadModelsButton.IsEnabled = true; }
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        var cfg = Translator.Setting.ActiveOpenAIConfig;
        if (string.IsNullOrWhiteSpace(cfg.ApiUrl))
        {
            SetStatus("Please set the API Base URL first.", isError: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(cfg.ModelName))
        {
            SetStatus("Please set a Model name first.", isError: true);
            return;
        }

        var ct = ResetActionCts();
        TestConnectionButton.IsEnabled = false;
        SetStatus("Testing connection...", isError: false, neutral: true);
        try
        {
            var (ok, message) = await TranslateAPI.TestConnectionAsync(cfg, ct);
            SetStatus(ok ? $"✓ {message}" : $"✗ {message}", isError: !ok);
        }
        catch (OperationCanceledException) { }
        finally { TestConnectionButton.IsEnabled = true; }
    }

    private CancellationToken ResetActionCts()
    {
        actionCts?.Cancel();
        actionCts?.Dispose();
        actionCts = new CancellationTokenSource();
        return actionCts.Token;
    }

    private void SetStatus(string text, bool isError, bool neutral = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        if (neutral)
            StatusText.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush");
        else
            StatusText.Foreground = isError
                ? new SolidColorBrush(Color.FromRgb(0xE0, 0x4F, 0x5F))
                : new SolidColorBrush(Color.FromRgb(0x2E, 0xA0, 0x43));
    }

    private void UpdateIndex()
    {
        var list = Translator.Setting.Configs[Api];
        ConfigIndexLabel.Text = $"{Translator.Setting.ConfigIndices[Api] + 1}/{list.Count}";
    }

    private void SyncPasswordBox()
    {
        isSyncingPassword = true;
        try { ApiKeyBox.Password = Translator.Setting.ActiveOpenAIConfig.ApiKey; }
        finally { isSyncingPassword = false; }
    }

    private void SwitchConfig(int index)
    {
        var list = Translator.Setting.Configs[Api];
        if (index < 0 || index >= list.Count) return;
        bool changed = Translator.Setting.ConfigIndices[Api] != index;
        if (changed) Translator.Setting.ConfigIndices[Api] = index;
        UpdateIndex();
        if (changed)
        {
            Translator.Setting.OnPropertyChanged(null);
            SyncPasswordBox();
            StatusText.Text = "";
        }
    }
}
