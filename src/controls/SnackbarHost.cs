using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace LiveCaptionsTranslator
{
    internal static class SnackbarHost
    {
        private static Snackbar? mainSnackbar;

        public static void Show(
            string title = "", string message = "", SnackbarType type = SnackbarType.Info,
            int width = 500, int timeout = 1, bool closeButton = false)
        {
            var presenter = (App.Current?.MainWindow as MainWindow)?.snackbarHost;
            if (presenter == null)
                return;

            var (appearance, symbol) = type switch
            {
                SnackbarType.Warning => (ControlAppearance.Caution, SymbolRegular.Alert24),
                SnackbarType.Error => (ControlAppearance.Danger, SymbolRegular.DismissCircle24),
                SnackbarType.Success => (ControlAppearance.Success, SymbolRegular.CheckmarkCircle24),
                _ => (ControlAppearance.Secondary, SymbolRegular.Info24)
            };

            mainSnackbar ??= new Snackbar(presenter);
            mainSnackbar.SetCurrentValue(Snackbar.TitleProperty, title);
            mainSnackbar.SetCurrentValue(ContentControl.ContentProperty, message);
            mainSnackbar.SetCurrentValue(Snackbar.AppearanceProperty, appearance);
            mainSnackbar.SetCurrentValue(Snackbar.IconProperty, new SymbolIcon(symbol));
            mainSnackbar.SetCurrentValue(Snackbar.TimeoutProperty, TimeSpan.FromSeconds(timeout));
            mainSnackbar.MinWidth = width;
            mainSnackbar.IsCloseButtonEnabled = closeButton;
            mainSnackbar.Show(true);
        }
    }

    public enum SnackbarType { Warning, Error, Success, Info }
}
