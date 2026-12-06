using System.Windows;
using System.Windows.Controls;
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

namespace LiveCaptionsTranslator
{
    public partial class SettingWindow : FluentWindow
    {
        private enum FieldKind { Text, Number, Toggle, Combo, EditableCombo, LMStudioModel }

        private sealed record FieldSpec(
            int Row,
            int Col,
            string Label,
            string Property,
            FieldKind Kind = FieldKind.Text,
            double Width = 200,
            int ColSpan = 1,
            string? Info = null,
            double InfoWidth = 250,
            (string Label, string Value)[]? Options = null);

        private static readonly (string Api, FieldSpec[] Fields)[] ApiSchemas =
        [
            ("Ollama", [
                new(0, 0, "Model Name", "ModelName", Width: 130),
                new(1, 0, "Temperature", "Temperature", FieldKind.Number, Width: 130),
                new(0, 1, "API Url", "ApiUrl", Info: "No need to explicitly add `api/chat` suffix.", InfoWidth: 170),
            ]),
            ("LMStudio", [
                new(0, 0, "Model Name", "ModelName", FieldKind.LMStudioModel, Width: 250, ColSpan: 2),
                new(1, 0, "Temperature", "Temperature", FieldKind.Number, Width: 130),
                new(1, 1, "API Url (Base)", "ApiUrl", Info: "Base URL ending with `api/v1`. Chat endpoint and models are appended automatically."),
            ]),
            ("OpenAI", [
                new(0, 0, "Model Name", "ModelName", Width: 130),
                new(1, 0, "Temperature", "Temperature", FieldKind.Number, Width: 130),
                new(0, 1, "API URL (Base)", "ApiUrl", Info: "Use a Base URL ending with `/v1`. The selected protocol appends `/chat/completions` or `/responses` automatically. Streaming still requires endpoint support.", InfoWidth: 300),
                new(1, 1, "API Key", "ApiKey"),
                new(2, 0, "Protocol", "Protocol", FieldKind.Combo, Options: [("Chat Completions", "ChatCompletions"), ("Responses", "Responses")]),
                new(2, 1, "Streaming", "Stream", FieldKind.Toggle, Width: 100),
            ]),
            ("OpenRouter", [
                new(0, 0, "Model Name", "ModelName", Width: 130),
                new(1, 0, "Temperature", "Temperature", FieldKind.Number, Width: 130),
                new(0, 1, "API Key", "ApiKey"),
            ]),
            ("DeepL", [
                new(0, 0, "API Url", "ApiUrl"),
                new(1, 0, "API Key", "ApiKey"),
            ]),
            ("Youdao", [
                new(0, 0, "API Url", "ApiUrl"),
                new(1, 0, "APP Key", "AppKey"),
                new(1, 1, "APP Secret", "AppSecret"),
            ]),
            ("MTranServer", [
                new(0, 0, "Source Language", "SourceLanguage", FieldKind.EditableCombo, Width: 130,
                    Options: [("en", "en"), ("ja", "ja"), ("fr", "fr"), ("ko", "ko"), ("de", "de")]),
                new(0, 1, "API Url", "ApiUrl"),
                new(1, 1, "API Key", "ApiKey"),
            ]),
            ("Baidu", [
                new(0, 0, "API Url", "ApiUrl"),
                new(1, 0, "APP ID", "AppId"),
                new(1, 1, "APP Secret", "AppSecret"),
            ]),
            ("LibreTranslate", [
                new(0, 0, "API Url", "ApiUrl"),
                new(1, 0, "API Key", "ApiKey"),
            ]),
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
                foreach (var (api, _) in ApiSchemas)
                    UpdateIndexDisplay(api);
                if (NavPanel.Children[0] is Button first)
                    SelectButton(first);
            };
        }

        private void BuildSections()
        {
            sections["Prompt"] = PromptSection;
            NavPanel.Children.Add(CreateNavButton("Prompt", SymbolRegular.DocumentCatchUp16, isFirst: true));

            foreach (var (api, fields) in ApiSchemas)
            {
                NavPanel.Children.Add(CreateNavButton(api, null, isFirst: false));
                var section = CreateApiSection(api, fields);
                sections[api] = section;
                AllSettings.Children.Add(section);
            }
        }

        private Button CreateNavButton(string tag, SymbolRegular? icon, bool isFirst)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            if (icon.HasValue)
                panel.Children.Add(new SymbolIcon { Margin = new Thickness(0, 0, 10, 0), Symbol = icon.Value });
            panel.Children.Add(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = tag });

            var button = new Button
            {
                Margin = new Thickness(10, isFirst ? 10 : 5, 5, 0),
                Padding = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                Content = panel,
                Tag = tag
            };
            button.Click += (_, _) =>
            {
                SelectButton(button);
                if (sections.TryGetValue(tag, out var target))
                    target.BringIntoView();
            };
            return button;
        }

        private StackPanel CreateApiSection(string api, FieldSpec[] fields)
        {
            var indexText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = "1/1" };
            indexLabels[api] = indexText;

            var left = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Orientation = Orientation.Horizontal };
            left.Children.Add(new TextBlock { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold, Text = "Current Config: " });
            left.Children.Add(CreateActionButton(null, SymbolRegular.ChevronLeft12, new Thickness(0, 0, 10, 0), new Thickness(8, 4, 8, 4), () => SwitchConfig(api, Translator.Setting.ConfigIndices[api] - 1)));
            left.Children.Add(indexText);
            left.Children.Add(CreateActionButton(null, SymbolRegular.ChevronRight12, new Thickness(10, 0, 0, 0), new Thickness(8, 4, 8, 4), () => SwitchConfig(api, Translator.Setting.ConfigIndices[api] + 1)));

            var deleteFlyout = new Flyout { Content = new System.Windows.Controls.TextBlock { Width = 120, Text = "You must keep at least one config.", TextWrapping = TextWrapping.Wrap } };
            deleteFlyouts[api] = deleteFlyout;

            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal };
            right.Children.Add(CreateActionButton("New", null, new Thickness(0, 0, 10, 0), null, () => AddConfig(api)));
            right.Children.Add(CreateActionButton("Delete", null, new Thickness(0, 0, -10, 0), null, () => DeleteConfig(api)));
            right.Children.Add(deleteFlyout);

            var header = new Grid { Margin = new Thickness(15, 0, 15, 10) };
            header.Children.Add(left);
            header.Children.Add(right);

            var grid = new Grid();
            int maxRow = fields.Max(f => f.Row);
            int maxCol = fields.Max(f => f.Col + f.ColSpan - 1);
            for (int r = 0; r <= maxRow; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c <= maxCol; c++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            foreach (var f in fields)
                grid.Children.Add(CreateFieldControl(api, f));

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(new Separator { Margin = new Thickness(0, 0, 0, 10) });
            body.Children.Add(grid);

            var section = new StackPanel { Margin = new Thickness(20) };
            section.Children.Add(new TextBlock { Margin = new Thickness(10), FontSize = 20, FontWeight = FontWeights.Medium, Text = api });
            section.Children.Add(new Card { Padding = new Thickness(15), Content = body });
            return section;
        }

        private StackPanel CreateFieldControl(string api, FieldSpec spec)
        {
            var binding = new Binding($"[{api}].{spec.Property}")
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            };

            var container = new StackPanel { Margin = new Thickness(15, spec.Row == 0 ? 0 : 10, 0, 0) };
            Grid.SetRow(container, spec.Row);
            Grid.SetColumn(container, spec.Col);
            if (spec.ColSpan > 1)
                Grid.SetColumnSpan(container, spec.ColSpan);

            var labelRow = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal };
            labelRow.Children.Add(new TextBlock { Margin = new Thickness(2.5, 0, 0, 5), Text = spec.Label });
            if (spec.Info != null)
            {
                var flyout = new Flyout { Content = new TextBlock { Width = spec.InfoWidth, Text = spec.Info, TextWrapping = TextWrapping.Wrap } };
                var infoBtn = new System.Windows.Controls.Button
                {
                    Width = 15,
                    Height = 15,
                    Margin = new Thickness(-5, -3, 0, 0),
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Content = new SymbolIcon { Symbol = SymbolRegular.Info16 }
                };
                infoBtn.MouseEnter += (_, _) => flyout.Show();
                infoBtn.MouseLeave += (_, _) => flyout.Hide();
                labelRow.Children.Add(flyout);
                labelRow.Children.Add(infoBtn);
            }
            container.Children.Add(labelRow);

            UIElement editor = spec.Kind switch
            {
                FieldKind.Number => CreateNumberBox(spec.Width, binding),
                FieldKind.Toggle => CreateToggle(spec.Width, binding),
                FieldKind.Combo or FieldKind.EditableCombo => CreateComboBox(spec, binding),
                FieldKind.LMStudioModel => CreateLMStudioModelEditor(spec.Width, binding),
                _ => CreateTextBox(spec.Width, binding)
            };
            container.Children.Add(editor);
            return container;
        }

        private static TextBox CreateTextBox(double width, Binding binding)
        {
            var box = new TextBox { Width = width, Height = 30, Padding = new Thickness(10, 4, 10, 7), FontSize = 13.3 };
            box.SetBinding(System.Windows.Controls.TextBox.TextProperty, binding);
            return box;
        }

        private static NumberBox CreateNumberBox(double width, Binding binding)
        {
            var box = new NumberBox
            {
                Width = width,
                Height = 30,
                Padding = new Thickness(10, 4, 10, 7),
                ClearButtonEnabled = false,
                FontSize = 13.3,
                LargeChange = 1,
                Maximum = 2,
                Minimum = 0,
                SmallChange = 0.1
            };
            box.SetBinding(NumberBox.ValueProperty, binding);
            return box;
        }

        private static ToggleSwitch CreateToggle(double width, Binding binding)
        {
            var toggle = new ToggleSwitch { Width = width, Height = 30, Padding = new Thickness(10, 4, 10, 7), OffContent = "Off", OnContent = "On" };
            toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, binding);
            return toggle;
        }

        private static ComboBox CreateComboBox(FieldSpec spec, Binding binding)
        {
            bool editable = spec.Kind == FieldKind.EditableCombo;
            var combo = new ComboBox { Width = spec.Width, Height = 30, Padding = new Thickness(10, 4, 10, 7), FontSize = 13.3, IsEditable = editable };
            foreach (var (label, value) in spec.Options ?? [])
                combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            if (editable)
                combo.SetBinding(ComboBox.TextProperty, binding);
            else
            {
                combo.SelectedValuePath = "Tag";
                combo.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, binding);
            }
            return combo;
        }

        private StackPanel CreateLMStudioModelEditor(double width, Binding binding)
        {
            var combo = new ComboBox
            {
                Width = width,
                Height = 30,
                Padding = new Thickness(10, 4, 10, 7),
                FontSize = 13.3,
                IsEditable = true,
                DisplayMemberPath = "Id",
                SelectedValuePath = "Id"
            };
            combo.SetBinding(ComboBox.TextProperty, binding);
            combo.SelectionChanged += (_, e) =>
            {
                if (e.AddedItems.Count > 0 && e.AddedItems[0] is ModelsApiService.ModelInfo mi &&
                    Translator.Setting["LMStudio"] is LMStudioConfig config)
                {
                    config.ModelName = mi.Id;
                    combo.Text = mi.Id;
                }
            };

            var loadButton = new Button { Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4), Content = "Load Models" };
            loadButton.Click += async (_, _) => await LoadLMStudioModelsAsync(loadButton, combo);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(combo);
            row.Children.Add(loadButton);
            return row;
        }

        private static async Task LoadLMStudioModelsAsync(Button button, ComboBox combo)
        {
            string baseUrl = (Translator.Setting["LMStudio"] as LMStudioConfig)?.ApiUrl ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                System.Windows.MessageBox.Show("Please set the API URL first.", "Load Models", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            button.IsEnabled = false;
            try
            {
                var models = await ModelsApiService.FetchModelsAsync("LMStudio", baseUrl);
                combo.ItemsSource = models;
                System.Windows.MessageBox.Show(
                    models.Count > 0 ? $"Loaded {models.Count} model(s)." : "No models found or unable to connect. Check that the server is running.",
                    "Load Models",
                    System.Windows.MessageBoxButton.OK,
                    models.Count > 0 ? System.Windows.MessageBoxImage.Information : System.Windows.MessageBoxImage.Warning);
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        private static Button CreateActionButton(string? content, SymbolRegular? icon, Thickness margin, Thickness? padding, Action onClick)
        {
            var button = new Button { Margin = margin, Content = content };
            if (icon.HasValue)
                button.Icon = new SymbolIcon(icon.Value);
            if (padding.HasValue)
                button.Padding = padding.Value;
            button.Click += (_, _) => onClick();
            return button;
        }

        private void AddConfig(string api)
        {
            var configs = Translator.Setting.Configs[api];
            int nextIndex = Translator.Setting.ConfigIndices[api] + 1;
            var type = Type.GetType($"LiveCaptionsTranslator.models.{api}Config");
            var config = (type != null ? Activator.CreateInstance(type) as TranslateAPIConfig : null) ?? new TranslateAPIConfig();
            config.Owner = Translator.Setting;
            configs.Insert(nextIndex, config);
            SwitchConfig(api, nextIndex);
            Translator.Setting.OnPropertyChanged("Configs");
        }

        private void DeleteConfig(string api)
        {
            var configs = Translator.Setting.Configs[api];
            int index = Translator.Setting.ConfigIndices[api];
            if (configs.Count <= 1)
            {
                deleteFlyouts[api].Show();
                return;
            }
            configs.RemoveAt(index);
            SwitchConfig(api, Math.Clamp(index, 0, configs.Count - 1));
            Translator.Setting.OnPropertyChanged("Configs");
        }

        private void UpdateIndexDisplay(string api)
        {
            indexLabels[api].Text = $"{Translator.Setting.ConfigIndices[api] + 1}/{Translator.Setting.Configs[api].Count}";
        }

        private void SwitchConfig(string api, int index)
        {
            if (index < 0 || index >= Translator.Setting.Configs[api].Count)
                return;

            bool changed = Translator.Setting.ConfigIndices[api] != index;
            if (changed)
                Translator.Setting.ConfigIndices[api] = index;

            UpdateIndexDisplay(api);
            if (changed)
                Translator.Setting.OnPropertyChanged(null);
        }

        private void SelectButton(Button button)
        {
            if (currentSelected != null)
                currentSelected.Background = Brushes.Transparent;
            button.Background = (Brush)FindResource("ControlFillColorSecondaryBrush");
            currentSelected = button;
        }
    }
}
