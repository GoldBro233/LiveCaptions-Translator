using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using Button = Wpf.Ui.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = Wpf.Ui.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace LiveCaptionsTranslator;

public partial class SettingWindow : FluentWindow
{
    private enum FieldKind { Text, Number, Toggle, Combo, EditableCombo, LMStudioModel }

    private sealed record FieldSpec(
        int Row, int Col, string Label, string Property, FieldKind Kind = FieldKind.Text,
        double Width = 200, int ColSpan = 1, string? Info = null, double InfoWidth = 250, (string L, string V)[]? Options = null);

    private static readonly (string Api, FieldSpec[] Fields)[] Schemas =
    [
        ("Ollama", [
            new(0, 0, "Model Name", "ModelName", Width: 130),
            new(1, 0, "Temperature", "Temperature", FieldKind.Number, 130),
            new(0, 1, "API Url", "ApiUrl", Info: "No need to explicitly add `api/chat` suffix.", InfoWidth: 170),
        ]),
        ("LMStudio", [
            new(0, 0, "Model Name", "ModelName", FieldKind.LMStudioModel, 250, 2),
            new(1, 0, "Temperature", "Temperature", FieldKind.Number, 130),
            new(1, 1, "API Url (Base)", "ApiUrl", Info: "Base URL ending with `api/v1`. Chat endpoint and models are appended automatically."),
        ]),
        ("OpenAI", [
            new(0, 0, "Model Name", "ModelName", Width: 130),
            new(1, 0, "Temperature", "Temperature", FieldKind.Number, 130),
            new(0, 1, "API URL (Base)", "ApiUrl", Info: "Use a Base URL ending with `/v1`. The selected protocol appends `/chat/completions` or `/responses` automatically. Streaming still requires endpoint support.", InfoWidth: 300),
            new(1, 1, "API Key", "ApiKey"),
            new(2, 0, "Protocol", "Protocol", FieldKind.Combo, Options: [("Chat Completions", "ChatCompletions"), ("Responses", "Responses")]),
            new(2, 1, "Streaming", "Stream", FieldKind.Toggle, 100),
        ]),
        ("OpenRouter", [
            new(0, 0, "Model Name", "ModelName", Width: 130),
            new(1, 0, "Temperature", "Temperature", FieldKind.Number, 130),
            new(0, 1, "API Key", "ApiKey"),
        ]),
        ("DeepL", [new(0, 0, "API Url", "ApiUrl"), new(1, 0, "API Key", "ApiKey")]),
        ("Youdao", [new(0, 0, "API Url", "ApiUrl"), new(1, 0, "APP Key", "AppKey"), new(1, 1, "APP Secret", "AppSecret")]),
        ("MTranServer", [
            new(0, 0, "Source Language", "SourceLanguage", FieldKind.EditableCombo, 130,
                Options: [("en", "en"), ("ja", "ja"), ("fr", "fr"), ("ko", "ko"), ("de", "de")]),
            new(0, 1, "API Url", "ApiUrl"),
            new(1, 1, "API Key", "ApiKey"),
        ]),
        ("Baidu", [new(0, 0, "API Url", "ApiUrl"), new(1, 0, "APP ID", "AppId"), new(1, 1, "APP Secret", "AppSecret")]),
        ("LibreTranslate", [new(0, 0, "API Url", "ApiUrl"), new(1, 0, "API Key", "ApiKey")]),
    ];

    private readonly Dictionary<string, FrameworkElement> sections = new();
    private readonly Dictionary<string, TextBlock> indexLabels = new();
    private readonly Dictionary<string, Flyout> deleteFlyouts = new();
    private Button? currentSelected;

    public SettingWindow()
    {
        InitializeComponent();
        ApplicationThemeManager.ApplySystemTheme();
        DataContext = Translator.Setting;
        BuildSections();
        Loaded += (_, _) =>
        {
            SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            foreach (var (api, _) in Schemas) UpdateIndex(api);
            if (NavPanel.Children[0] is Button first) SelectButton(first);
        };
    }

    private void BuildSections()
    {
        sections["Prompt"] = PromptSection;
        NavPanel.Children.Add(CreateNavButton("Prompt", SymbolRegular.DocumentCatchUp16, true));
        foreach (var (api, fields) in Schemas)
        {
            NavPanel.Children.Add(CreateNavButton(api, null, false));
            var sec = CreateApiSection(api, fields);
            sections[api] = sec;
            AllSettings.Children.Add(sec);
        }
    }

    private Button CreateNavButton(string tag, SymbolRegular? icon, bool first)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon.HasValue) panel.Children.Add(new SymbolIcon { Margin = new Thickness(0, 0, 10, 0), Symbol = icon.Value });
        panel.Children.Add(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = tag });

        var btn = new Button
        {
            Margin = new Thickness(10, first ? 10 : 5, 5, 0),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent,
            Content = panel
        };
        btn.Click += (_, _) => { SelectButton(btn); sections.GetValueOrDefault(tag)?.BringIntoView(); };
        return btn;
    }

    private StackPanel CreateApiSection(string api, FieldSpec[] fields)
    {
        var idxText = indexLabels[api] = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = "1/1" };
        var left = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Orientation = Orientation.Horizontal };
        left.Children.Add(new TextBlock { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold, Text = "Current Config: " });
        left.Children.Add(MakeBtn(null, SymbolRegular.ChevronLeft12, new(0, 0, 10, 0), new(8, 4, 8, 4), () => SwitchConfig(api, Translator.Setting.ConfigIndices[api] - 1)));
        left.Children.Add(idxText);
        left.Children.Add(MakeBtn(null, SymbolRegular.ChevronRight12, new(10, 0, 0, 0), new(8, 4, 8, 4), () => SwitchConfig(api, Translator.Setting.ConfigIndices[api] + 1)));

        var flyout = deleteFlyouts[api] = new Flyout { Content = new System.Windows.Controls.TextBlock { Width = 120, Text = "You must keep at least one config.", TextWrapping = TextWrapping.Wrap } };
        var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal };
        right.Children.Add(MakeBtn("New", null, new(0, 0, 10, 0), null, () => AddConfig(api)));
        right.Children.Add(MakeBtn("Delete", null, new(0, 0, -10, 0), null, () => DeleteConfig(api)));
        right.Children.Add(flyout);

        var header = new Grid { Margin = new Thickness(15, 0, 15, 10) };
        header.Children.Add(left);
        header.Children.Add(right);

        var grid = new Grid();
        for (int r = 0; r <= fields.Max(f => f.Row); r++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int c = 0; c <= fields.Max(f => f.Col + f.ColSpan - 1); c++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        foreach (var f in fields) grid.Children.Add(CreateField(api, f));

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(new Separator { Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(grid);

        var sec = new StackPanel { Margin = new Thickness(20) };
        sec.Children.Add(new TextBlock { Margin = new Thickness(10), FontSize = 20, FontWeight = FontWeights.Medium, Text = api });
        sec.Children.Add(new Card { Padding = new Thickness(15), Content = body });
        return sec;
    }

    private StackPanel CreateField(string api, FieldSpec s)
    {
        var binding = new Binding($"[{api}].{s.Property}") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };
        var box = new StackPanel { Margin = new Thickness(15, s.Row == 0 ? 0 : 10, 0, 0) };
        Grid.SetRow(box, s.Row);
        Grid.SetColumn(box, s.Col);
        if (s.ColSpan > 1) Grid.SetColumnSpan(box, s.ColSpan);

        var labelRow = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal };
        labelRow.Children.Add(new TextBlock { Margin = new Thickness(2.5, 0, 0, 5), Text = s.Label });
        if (s.Info != null)
        {
            var fly = new Flyout { Content = new TextBlock { Width = s.InfoWidth, Text = s.Info, TextWrapping = TextWrapping.Wrap } };
            var info = new System.Windows.Controls.Button { Width = 15, Height = 15, Margin = new(-5, -3, 0, 0), Padding = new(0), Background = Brushes.Transparent, BorderThickness = new(0), Content = new SymbolIcon { Symbol = SymbolRegular.Info16 } };
            info.MouseEnter += (_, _) => fly.Show();
            info.MouseLeave += (_, _) => fly.Hide();
            labelRow.Children.Add(fly);
            labelRow.Children.Add(info);
        }
        box.Children.Add(labelRow);
        box.Children.Add(BuildEditor(s, binding));
        return box;
    }

    private static T Styled<T>(T c, double width) where T : Control
    {
        c.Width = width;
        c.Height = 30;
        c.Padding = new Thickness(10, 4, 10, 7);
        c.FontSize = 13.3;
        return c;
    }

    private UIElement BuildEditor(FieldSpec s, Binding binding)
    {
        switch (s.Kind)
        {
            case FieldKind.Number:
                var num = Styled(new NumberBox { ClearButtonEnabled = false, LargeChange = 1, Maximum = 2, Minimum = 0, SmallChange = 0.1 }, s.Width);
                num.SetBinding(NumberBox.ValueProperty, binding);
                return num;
            case FieldKind.Toggle:
                var tog = Styled(new ToggleSwitch { OffContent = "Off", OnContent = "On" }, s.Width);
                tog.SetBinding(ToggleButton.IsCheckedProperty, binding);
                return tog;
            case FieldKind.Combo or FieldKind.EditableCombo:
                bool ed = s.Kind == FieldKind.EditableCombo;
                var cb = Styled(new ComboBox { IsEditable = ed }, s.Width);
                foreach (var (l, v) in s.Options ?? []) cb.Items.Add(new ComboBoxItem { Content = l, Tag = v });
                if (ed) cb.SetBinding(ComboBox.TextProperty, binding);
                else { cb.SelectedValuePath = "Tag"; cb.SetBinding(Selector.SelectedValueProperty, binding); }
                return cb;
            case FieldKind.LMStudioModel:
                var modelCb = Styled(new ComboBox { IsEditable = true, DisplayMemberPath = "Id", SelectedValuePath = "Id" }, s.Width);
                modelCb.SetBinding(ComboBox.TextProperty, binding);
                modelCb.SelectionChanged += (_, e) =>
                {
                    if (e.AddedItems.Count > 0 && e.AddedItems[0] is ModelsApiService.ModelInfo mi && Translator.Setting["LMStudio"] is LMStudioConfig cfg)
                    {
                        cfg.ModelName = mi.Id;
                        modelCb.Text = mi.Id;
                    }
                };
                var loadBtn = new Button { Margin = new(10, 0, 0, 0), Padding = new(8, 4, 8, 4), Content = "Load Models" };
                loadBtn.Click += async (_, _) => await LoadLMStudioModelsAsync(loadBtn, modelCb);
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(modelCb);
                row.Children.Add(loadBtn);
                return row;
            default:
                var tb = Styled(new TextBox(), s.Width);
                tb.SetBinding(System.Windows.Controls.TextBox.TextProperty, binding);
                return tb;
        }
    }

    private static async Task LoadLMStudioModelsAsync(Button btn, ComboBox combo)
    {
        string baseUrl = (Translator.Setting["LMStudio"] as LMStudioConfig)?.ApiUrl ?? "";
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            System.Windows.MessageBox.Show("Please set the API URL first.", "Load Models", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        btn.IsEnabled = false;
        try
        {
            var models = await ModelsApiService.FetchModelsAsync("LMStudio", baseUrl);
            combo.ItemsSource = models;
            System.Windows.MessageBox.Show(
                models.Count > 0 ? $"Loaded {models.Count} model(s)." : "No models found or unable to connect. Check that the server is running.",
                "Load Models", System.Windows.MessageBoxButton.OK,
                models.Count > 0 ? System.Windows.MessageBoxImage.Information : System.Windows.MessageBoxImage.Warning);
        }
        finally { btn.IsEnabled = true; }
    }

    private static Button MakeBtn(string? text, SymbolRegular? icon, Thickness margin, Thickness? padding, Action onClick)
    {
        var btn = new Button { Margin = margin, Content = text };
        if (icon.HasValue) btn.Icon = new SymbolIcon(icon.Value);
        if (padding.HasValue) btn.Padding = padding.Value;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void AddConfig(string api)
    {
        var list = Translator.Setting.Configs[api];
        int next = Translator.Setting.ConfigIndices[api] + 1;
        var cfg = TranslateAPIConfig.CreateDefault(api);
        cfg.Owner = Translator.Setting;
        list.Insert(next, cfg);
        SwitchConfig(api, next);
        Translator.Setting.OnPropertyChanged("Configs");
    }

    private void DeleteConfig(string api)
    {
        var list = Translator.Setting.Configs[api];
        int idx = Translator.Setting.ConfigIndices[api];
        if (list.Count <= 1) { deleteFlyouts[api].Show(); return; }
        list.RemoveAt(idx);
        SwitchConfig(api, Math.Clamp(idx, 0, list.Count - 1));
        Translator.Setting.OnPropertyChanged("Configs");
    }

    private void UpdateIndex(string api) =>
        indexLabels[api].Text = $"{Translator.Setting.ConfigIndices[api] + 1}/{Translator.Setting.Configs[api].Count}";

    private void SwitchConfig(string api, int index)
    {
        if (index < 0 || index >= Translator.Setting.Configs[api].Count) return;
        bool changed = Translator.Setting.ConfigIndices[api] != index;
        if (changed) Translator.Setting.ConfigIndices[api] = index;
        UpdateIndex(api);
        if (changed) Translator.Setting.OnPropertyChanged(null);
    }

    private void SelectButton(Button btn)
    {
        if (currentSelected != null) currentSelected.Background = Brushes.Transparent;
        btn.Background = (Brush)FindResource("ControlFillColorSecondaryBrush");
        currentSelected = btn;
    }
}
