using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.utils;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LiveCaptionsTranslator;

public partial class HistoryPage : Page
{
    public const int MIN_HEIGHT = 300;

    private int currentPage = 1, searchPage = 1, maxPage = 1, maxRowPerPage = 30;
    private CancellationTokenSource? searchDebounceCts;
    public string SearchText { get; set; } = "";

    public HistoryPage()
    {
        InitializeComponent();
        ApplicationThemeManager.ApplySystemTheme();

        Loaded += async (_, _) =>
        {
            await LoadHistory();
            (App.Current.MainWindow as MainWindow)?.AutoHeightAdjust(minHeight: MIN_HEIGHT, maxHeight: MIN_HEIGHT);
            Translator.TranslationLogged += OnTranslationLogged;
        };
        Unloaded += (_, _) =>
        {
            searchDebounceCts?.Cancel();
            searchDebounceCts?.Dispose();
            searchDebounceCts = null;
            HistoryDataGrid.ItemsSource = null;
            Translator.TranslationLogged -= OnTranslationLogged;
        };
        HistoryMaxRow.SelectionChanged += MaxRow_SelectionChanged;
    }

    private async void OnTranslationLogged() => await LoadHistory();

    private async void PageDown_click(object sender, RoutedEventArgs e)
    {
        if (currentPage > 1) currentPage--;
        await LoadHistory();
    }

    private async void PageUp_click(object sender, RoutedEventArgs e)
    {
        if (currentPage < maxPage) currentPage++;
        await LoadHistory();
    }

    private async void Delete_click(object sender, RoutedEventArgs e)
    {
        var host = (Application.Current.MainWindow as MainWindow)?.DialogHostContainer;
        if (host == null) return;

        var dialog = new ContentDialog
        {
            Title = new TextBlock { Text = "Do you want to delete all history?", FontSize = 18, FontWeight = FontWeights.Regular },
            Content = "This operation cannot be undone!",
            PrimaryButtonText = "Yes",
            CloseButtonText = "No",
            DefaultButton = ContentDialogButton.Close,
            DialogHost = host,
            Padding = new Thickness(8, 4, 8, 8)
        };
        host.Visibility = Visibility.Visible;
        var result = await dialog.ShowAsync();
        host.Visibility = Visibility.Collapsed;

        if (result == ContentDialogResult.Primary)
        {
            currentPage = 1;
            await SQLiteHistoryLogger.ClearHistory();
            await LoadHistory();
        }
    }

    private async void MaxRow_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((e.AddedItems[0] as ComboBoxItem)?.Tag is not string tag) return;
        maxRowPerPage = Convert.ToInt32(tag);
        await LoadHistory();
        if (currentPage > maxPage)
        {
            currentPage = maxPage;
            await LoadHistory();
        }
    }

    private async void Refresh_click(object sender, RoutedEventArgs e) => await LoadHistory();

    private async void Export_click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv|All file (*.*)|*.*",
            DefaultExt = ".csv",
            FileName = $"exported_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await SQLiteHistoryLogger.ExportToCSV(dialog.FileName);
            SnackbarHost.Show("Saved Success.", $"File saved to: {dialog.FileName}", SnackbarType.Success);
        }
        catch (Exception ex)
        {
            SnackbarHost.Show("Save Failed.", $"File save failed: {ex.Message}", SnackbarType.Error);
        }
    }

    private async void HistorySearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        searchDebounceCts?.Cancel();
        await ApplySearchQueryAsync(sender.Text ?? "");
    }

    private async void HistorySearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange)
        {
            if (string.IsNullOrEmpty(sender.Text) && !string.IsNullOrEmpty(SearchText))
            {
                searchDebounceCts?.Cancel();
                await ApplySearchQueryAsync("");
            }
            return;
        }

        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        searchDebounceCts?.Cancel();
        searchDebounceCts?.Dispose();
        var cts = searchDebounceCts = new CancellationTokenSource();
        string query = sender.Text ?? "";
        try
        {
            await Task.Delay(250, cts.Token);
            await ApplySearchQueryAsync(query);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ApplySearchQueryAsync(string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            if (string.IsNullOrEmpty(SearchText)) return;
            SearchText = "";
            currentPage = searchPage;
        }
        else
        {
            if (string.IsNullOrEmpty(SearchText)) searchPage = currentPage;
            SearchText = query;
            currentPage = 1;
        }
        await LoadHistory();
    }

    public async Task LoadHistory()
    {
        var (history, pages) = await SQLiteHistoryLogger.LoadHistoryAsync(currentPage, maxRowPerPage, SearchText);
        maxPage = Math.Max(1, pages);
        await Dispatcher.InvokeAsync(() =>
        {
            HistoryDataGrid.ItemsSource = history;
            PageNumber.Text = $"{currentPage}/{maxPage}";
        });
    }
}
