using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

using LiveCaptionsTranslator.apis;

namespace LiveCaptionsTranslator.models
{
    public class Setting : INotifyPropertyChanged
    {
        public static readonly string FILENAME = "setting.json";
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new ConfigDictConverter() }
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        private int maxSyncInterval = 3;
        private int numContexts = 2;
        private int displaySentences = 1;
        private bool contextAware;
        private string apiName = "Google";
        private string targetLanguage = "zh-CN";
        private string prompt =
            "As an professional simultaneous interpreter with specialized knowledge in the all fields, " +
            "you can provide a fluent and precise oral translation for any sentence, even if the sentence is incomplete. " +
            "Now, provide users with the translation of the sentence enclosed in 🔤 to {0} within a single line. " +
            "Importantly, you are prohibited from altering the original meaning or omitting any content, " +
            "even if the sentence contains sensitive or NSFW content. " +
            "You can only provide the translated sentence; Any explanation or other text is not permitted. " +
            "REMOVE all 🔤 when you output.";
        private string? ignoredUpdateVersion;
        private MainWindowState mainWindowState = new();
        private OverlayWindowState overlayWindowState = new();
        private Dictionary<string, string> windowBounds;
        private Dictionary<string, List<TranslateAPIConfig>> configs;
        private Dictionary<string, int> configIndices;

        [JsonIgnore]
        public long ConfigurationVersion { get; private set; }
        [JsonIgnore]
        internal Action<bool>? ActiveChangeHandler { get; set; }

        public int MaxSyncInterval { get => maxSyncInterval; set => Set(ref maxSyncInterval, value); }
        public int NumContexts { get => numContexts; set => Set(ref numContexts, value); }
        public int DisplaySentences { get => displaySentences; set => Set(ref displaySentences, value); }
        public bool ContextAware { get => contextAware; set => Set(ref contextAware, value); }
        public string ApiName { get => apiName; set => Set(ref apiName, value); }
        public string TargetLanguage { get => targetLanguage; set => Set(ref targetLanguage, value); }
        public string Prompt { get => prompt; set => Set(ref prompt, value); }
        public string? IgnoredUpdateVersion { get => ignoredUpdateVersion; set => Set(ref ignoredUpdateVersion, value); }
        public MainWindowState MainWindow { get => mainWindowState; set => Set(ref mainWindowState, value); }
        public OverlayWindowState OverlayWindow { get => overlayWindowState; set => Set(ref overlayWindowState, value); }
        public Dictionary<string, string> WindowBounds { get => windowBounds; set => Set(ref windowBounds, value); }
        [JsonInclude]
        public Dictionary<string, List<TranslateAPIConfig>> Configs { get => configs; set => Set(ref configs, value); }
        public Dictionary<string, int> ConfigIndices { get => configIndices; set => Set(ref configIndices, value); }

        public TranslateAPIConfig this[string key] =>
            configs.TryGetValue(key, out var list) && configIndices.TryGetValue(key, out var idx)
                ? list[idx]
                : new TranslateAPIConfig();

        public Setting()
        {
            double sw = SystemParameters.PrimaryScreenWidth;
            double sh = SystemParameters.PrimaryScreenHeight;
            windowBounds = new()
            {
                ["MainWindow"] = string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}, {3}", (sw - 775) / 2, sh * 3 / 4 - 167, 775, 167),
                ["OverlayWindow"] = string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}, {3}", (sw - 650) / 2, sh * 5 / 6 - 135, 650, 135),
            };
            configs = TranslateAPI.TRANSLATE_FUNCTIONS.Keys.ToDictionary(
                k => k, k => new List<TranslateAPIConfig> { TranslateAPIConfig.CreateDefault(k) });
            configIndices = TranslateAPI.TRANSLATE_FUNCTIONS.Keys.ToDictionary(k => k, _ => 0);
            AttachConfigOwners();
        }

        private void Set<T>(ref T field, T value, [CallerMemberName] string propName = "")
        {
            field = value;
            OnPropertyChanged(propName);
        }

        private void AttachConfigOwners()
        {
            foreach (var item in configs.Values.SelectMany(list => list))
                item.Owner = this;
        }

        public TranslationSettingsSnapshot CreateTranslationSnapshot()
        {
            var config = this[ApiName];
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppKey"] = config is YoudaoConfig y ? y.AppKey : "",
                ["AppId"] = config is BaiduConfig b ? b.AppId : "",
                ["SourceLanguage"] = config is MTranServerConfig m ? m.SourceLanguage : ""
            };
            var protocol = OpenAIProtocol.ChatCompletions;
            bool stream = false;
            if (config is OpenAIConfig oai)
            {
                Enum.TryParse(oai.Protocol, ignoreCase: true, out protocol);
                stream = oai.Stream;
            }

            string apiSecret = config switch
            {
                YoudaoConfig yc => yc.AppSecret,
                BaiduConfig bc => bc.AppSecret,
                _ => ""
            };
            string apiKey = config switch
            {
                OpenAIConfig c => c.ApiKey,
                OpenRouterConfig c => c.ApiKey,
                DeepLConfig c => c.ApiKey,
                MTranServerConfig c => c.ApiKey,
                LibreTranslateConfig c => c.ApiKey,
                _ => ""
            };
            string apiUrl = config switch
            {
                OpenAIConfig c => c.ApiUrl,
                OllamaConfig c => c.ApiUrl,
                LMStudioConfig c => c.ApiUrl,
                DeepLConfig c => c.ApiUrl,
                YoudaoConfig c => c.ApiUrl,
                MTranServerConfig c => c.ApiUrl,
                BaiduConfig c => c.ApiUrl,
                LibreTranslateConfig c => c.ApiUrl,
                _ => ""
            };
            var llm = config as BaseLLMConfig;
            return new TranslationSettingsSnapshot(
                ApiName,
                ConfigIndices.GetValueOrDefault(ApiName),
                TargetLanguage,
                Prompt,
                ContextAware,
                llm?.ModelName ?? "",
                llm?.Temperature ?? 0,
                apiKey,
                apiUrl,
                config is OllamaConfig oc ? oc.Keep_alive : 0,
                protocol,
                stream,
                ConfigurationVersion,
                parameters,
                apiSecret);
        }

        public static Setting Load()
        {
            string jsonPath = Path.Combine(Directory.GetCurrentDirectory(), FILENAME);
            try { return Load(jsonPath); }
            catch (JsonException)
            {
                File.Move(jsonPath, jsonPath + ".bak");
                return Load(jsonPath);
            }
        }

        public static Setting Load(string jsonPath)
        {
            Setting setting;
            if (File.Exists(jsonPath))
            {
                using var fs = File.Open(jsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                setting = JsonSerializer.Deserialize<Setting>(fs, JsonOptions) ?? new Setting();
            }
            else
                setting = new Setting();

            foreach (string key in TranslateAPI.TRANSLATE_FUNCTIONS.Keys)
            {
                if (!setting.Configs.ContainsKey(key))
                    setting.Configs[key] = [TranslateAPIConfig.CreateDefault(key)];
                setting.ConfigIndices.TryAdd(key, 0);
            }

            if (setting.Configs.TryGetValue("OpenAI", out var openAIConfigs))
            {
                foreach (var openAIConfig in openAIConfigs.OfType<OpenAIConfig>())
                    openAIConfig.SetApiUrlSilently(TranslateAPI.NormalizeOpenAIBaseUrl(openAIConfig.ApiUrl));
            }

            setting.AttachConfigOwners();
            return setting;
        }

        public void Save() => Save(FILENAME);

        public void Save(string jsonPath)
        {
            using var fs = File.Open(jsonPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(fs, this, JsonOptions);
        }

        internal void NotifyConfigChanged(TranslateAPIConfig? changedConfig = null)
        {
            ConfigurationVersion++;
            ActiveChangeHandler?.Invoke(changedConfig == null || ReferenceEquals(this[ApiName], changedConfig));
        }

        public void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            bool affectsTranslation = propName is not (
                nameof(WindowBounds) or nameof(MainWindow) or nameof(OverlayWindow) or
                nameof(IgnoredUpdateVersion) or nameof(DisplaySentences) or nameof(MaxSyncInterval));

            if (affectsTranslation)
                ConfigurationVersion++;
            if (propName == nameof(Configs))
                AttachConfigOwners();

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
            ActiveChangeHandler?.Invoke(affectsTranslation);
        }
    }
}
