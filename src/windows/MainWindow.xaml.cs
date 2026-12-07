using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.utils;
using LiveCaptionsTranslator.Utils;
using Button = Wpf.Ui.Controls.Button;

namespace LiveCaptionsTranslator;

public partial class MainWindow : FluentWindow
{
    public OverlayWindow? OverlayWindow { get; set; }
    public bool IsAutoHeight { get; set; } = true;

    public MainWindow()
    {
        InitializeComponent();
        ApplicationThemeManager.ApplySystemTheme();

        Loaded += (_, _) =>
        {
            SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            RootNavigation.Navigate(typeof(CaptionPage));
            IsAutoHeight = true;
            CheckForFirstUse();
            _ = CheckForUpdates();
        };

        RestoreWindowBounds(this, 775, 167, 3.0 / 4.0);
        ToggleTopmost(Translator.Setting.MainWindow.Topmost);
        ShowLogCard(Translator.Setting.MainWindow.CaptionLogEnabled);
    }

    private static void RestoreWindowBounds(Window window, double defaultWidth, double defaultHeight, double heightFraction)
    {
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var primaryScreen = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var state = ClampOrDefaultBounds(
            WindowHandler.LoadState(window, Translator.Setting),
            virtualScreen, primaryScreen, defaultWidth, defaultHeight, heightFraction);
        WindowHandler.RestoreState(window, state);
    }

    internal static Rect ClampOrDefaultBounds(
        Rect state, Rect virtualScreen, Rect primaryScreen, double defaultWidth, double defaultHeight, double heightFraction)
    {
        bool visible = state.Width > 0 && state.Height > 0 &&
            state.Right >= virtualScreen.Left + 60 &&
            state.Left <= virtualScreen.Right - 60 &&
            state.Bottom >= virtualScreen.Top + 40 &&
            state.Top <= virtualScreen.Bottom - 40;
        return visible
            ? state
            : new Rect(
                primaryScreen.Left + (primaryScreen.Width - defaultWidth) / 2,
                primaryScreen.Top + primaryScreen.Height * heightFraction - defaultHeight,
                defaultWidth, defaultHeight);
    }

    private void TopmostButton_Click(object sender, RoutedEventArgs e) => ToggleTopmost(!Topmost);

    private void OverlayModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (OverlayWindow == null)
        {
            if (OverlayModeButton.Icon is SymbolIcon openIcon) { openIcon.Symbol = SymbolRegular.ClosedCaption24; openIcon.Filled = true; }
            OverlayWindow = new OverlayWindow();
            OverlayWindow.SizeChanged += (_, _) => WindowHandler.SaveState(OverlayWindow, Translator.Setting);
            OverlayWindow.LocationChanged += (_, _) => WindowHandler.SaveState(OverlayWindow, Translator.Setting);
            OverlayWindow.ClickThroughChanged += UpdateOverlayClickThroughButton;
            OverlayWindow.Closed += (_, _) =>
            {
                OverlayWindow = null;
                OverlayClickThroughButton.Visibility = Visibility.Collapsed;
                UpdateOverlayClickThroughButton(false);
                if (OverlayModeButton.Icon is SymbolIcon closeIcon)
                {
                    closeIcon.Symbol = SymbolRegular.ClosedCaptionOff24;
                    closeIcon.Filled = false;
                }
            };
            RestoreWindowBounds(OverlayWindow, 650, 135, 5.0 / 6.0);
            OverlayWindow.Show();
            OverlayClickThroughButton.Visibility = Visibility.Visible;
            UpdateOverlayClickThroughButton(false);
            return;
        }

        OverlayWindow.Close();
    }

    private void OverlayClickThroughButton_Click(object sender, RoutedEventArgs e)
    {
        if (OverlayWindow == null) return;
        OverlayWindow.SetClickThrough(!OverlayWindow.IsClickThrough);
    }

    private void UpdateOverlayClickThroughButton(bool clickThrough)
    {
        if (OverlayClickThroughButton.Icon is SymbolIcon icon)
        {
            icon.Symbol = clickThrough ? SymbolRegular.LockClosed16 : SymbolRegular.LockOpen16;
            icon.Filled = clickThrough;
        }
        OverlayClickThroughButton.ToolTip = clickThrough ? "Unlock Overlay Click-Through" : "Lock Overlay Click-Through";
    }

    private void LogOnlyButton_Click(object sender, RoutedEventArgs e)
    {
        Translator.LogOnlyFlag = !Translator.LogOnlyFlag;
        if ((sender as Button)?.Icon is SymbolIcon icon)
            icon.Filled = Translator.LogOnlyFlag;
        Translator.ClearContexts();
    }

    private void CaptionLogButton_Click(object sender, RoutedEventArgs e)
    {
        Translator.Setting.MainWindow.CaptionLogEnabled = !Translator.Setting.MainWindow.CaptionLogEnabled;
        ShowLogCard(Translator.Setting.MainWindow.CaptionLogEnabled);
        CaptionPage.Instance?.AutoHeight();
    }

    private void MainWindow_LocationChanged(object sender, EventArgs e) => WindowHandler.SaveState(sender as Window, Translator.Setting);

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        MainWindow_LocationChanged(sender, e);
        IsAutoHeight = false;
    }

    public void ToggleTopmost(bool enabled)
    {
        if (TopmostButton.Icon is SymbolIcon icon)
            icon.Filled = enabled;
        Topmost = enabled;
        Translator.Setting.MainWindow.Topmost = enabled;
    }

    private void CheckForFirstUse()
    {
        if (!Translator.FirstUseFlag)
            return;
        RootNavigation.Navigate(typeof(SettingPage));
        if (Translator.Window != null)
            LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);
        Dispatcher.InvokeAsync(() => new WelcomeWindow { Owner = this }.Show(), DispatcherPriority.Background);
    }

    private async Task CheckForUpdates()
    {
        if (Translator.FirstUseFlag)
            return;

        string latestVersion;
        try { latestVersion = await UpdateUtil.GetLatestVersion(); }
        catch (Exception ex)
        {
            SnackbarHost.Show("[ERROR] Update Check Failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true);
            return;
        }

        var currentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
        if (string.IsNullOrEmpty(latestVersion) || latestVersion == currentVersion || latestVersion == Translator.Setting.IgnoredUpdateVersion)
            return;

        var dialog = new Wpf.Ui.Controls.MessageBox
        {
            Title = "New Version Available",
            Content = $"A new version has been detected: {latestVersion}\nCurrent version: {currentVersion}\nPlease visit GitHub to download the latest release.",
            PrimaryButtonText = "Update",
            CloseButtonText = "Ignore this version"
        };
        if (await dialog.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary)
        {
            try { Process.Start(new ProcessStartInfo { FileName = UpdateUtil.GitHubReleasesUrl, UseShellExecute = true }); }
            catch (Exception ex)
            {
                SnackbarHost.Show("[ERROR] Open Browser Failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true);
            }
        }
        else
        {
            Translator.Setting.IgnoredUpdateVersion = latestVersion;
        }
    }

    public void ShowLogCard(bool enabled)
    {
        if (CaptionLogButton.Icon is SymbolIcon icon)
        {
            icon.Symbol = enabled ? SymbolRegular.History24 : SymbolRegular.HistoryDismiss24;
            CaptionPage.Instance?.CollapseTranslatedCaption(enabled);
        }
    }

    public void AutoHeightAdjust(int minHeight = -1, int maxHeight = -1)
    {
        if (minHeight > 0 && Height < minHeight)
        {
            Height = minHeight;
            IsAutoHeight = true;
        }
        if (IsAutoHeight && maxHeight > 0 && Height > maxHeight)
            Height = maxHeight;
    }
}
