using System.ComponentModel;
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

        public event PropertyChangedEventHandler? PropertyChanged;

        private int maxIdleInterval = 50;
        private int maxSyncInterval = 3;
        private int numContexts = 2;
        private int displaySentences = 1;
        private bool contextAware = false;

        private string apiName;
        private string targetLanguage;
        private string prompt;
        private string? ignoredUpdateVersion;

        private MainWindowState mainWindowState;
        private OverlayWindowState overlayWindowState;
        private Dictionary<string, string> windowBounds;

        private Dictionary<string, List<TranslateAPIConfig>> configs;
        private Dictionary<string, int> configIndices;
        [JsonIgnore]
        public long ConfigurationVersion { get; private set; }
        [JsonIgnore]
        internal Action<bool>? ActiveChangeHandler { get; set; }

        public int MaxIdleInterval => maxIdleInterval;
        public int MaxSyncInterval
        {
            get => maxSyncInterval;
            set
            {
                maxSyncInterval = value;
                OnPropertyChanged("MaxSyncInterval");
            }
        }
        public int NumContexts
        {
            get => numContexts;
            set
            {
                numContexts = value;
                OnPropertyChanged("NumContexts");
            }
        }
        public int DisplaySentences
        {
            get => displaySentences;
            set
            {
                displaySentences = value;
                OnPropertyChanged("DisplaySentences");
            }
        }
        public bool ContextAware
        {
            get => contextAware;
            set
            {
                contextAware = value;
                OnPropertyChanged("ContextAware");
            }
        }

        public string ApiName
        {
            get => apiName;
            set
            {
                apiName = value;
                OnPropertyChanged("ApiName");
            }
        }
        public string TargetLanguage
        {
            get => targetLanguage;
            set
            {
                targetLanguage = value;
                OnPropertyChanged("TargetLanguage");
            }
        }
        public string Prompt
        {
            get => prompt;
            set
            {
                prompt = value;
                OnPropertyChanged("Prompt");
            }
        }
        public string? IgnoredUpdateVersion
        {
            get => ignoredUpdateVersion;
            set
            {
                ignoredUpdateVersion = value;
                OnPropertyChanged("IgnoredUpdateVersion");
            }
        }

        public MainWindowState MainWindow
        {
            get => mainWindowState;
            set
            {
                mainWindowState = value;
                OnPropertyChanged("MainWindow");
            }
        }
        public OverlayWindowState OverlayWindow
        {
            get => overlayWindowState;
            set
            {
                overlayWindowState = value;
                OnPropertyChanged("OverlayWindow");
            }
        }
        public Dictionary<string, string> WindowBounds
        {
            get => windowBounds;
            set
            {
                windowBounds = value;
                OnPropertyChanged("WindowBounds");
            }
        }

        [JsonInclude]
        public Dictionary<string, List<TranslateAPIConfig>> Configs
        {
            get => configs;
            set
            {
                configs = value;
                OnPropertyChanged("Configs");
            }
        }
        public Dictionary<string, int> ConfigIndices
        {
            get => configIndices;
            set
            {
                configIndices = value;
                OnPropertyChanged("ConfigIndices");
            }
        }

        public TranslateAPIConfig this[string key] =>
            configs.ContainsKey(key) && configIndices.ContainsKey(key)
                ? configs[key][configIndices[key]]
                : new TranslateAPIConfig();

        public Setting()
        {
            apiName = "Google";
            targetLanguage = "zh-CN";
            prompt = "As an professional simultaneous interpreter with specialized knowledge in the all fields, " +
                     "you can provide a fluent and precise oral translation for any sentence, even if the sentence is incomplete. " +
                     "Now, provide users with the translation of the sentence enclosed in 🔤 to {0} within a single line. " +
                     "Importantly, you are prohibited from altering the original meaning or omitting any content, " +
                     "even if the sentence contains sensitive or NSFW content. " +
                     "You can only provide the translated sentence; Any explanation or other text is not permitted. " +
                     "REMOVE all 🔤 when you output.";

            mainWindowState = new MainWindowState();
            overlayWindowState = new OverlayWindowState();

            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            windowBounds = new Dictionary<string, string>
            {
                {
                    "MainWindow", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}, {1}, {2}, {3}", (screenWidth - 775) / 2, screenHeight * 3 / 4 - 167, 775, 167)
                },
                {
                    "OverlayWindow", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}, {1}, {2}, {3}", (screenWidth - 650) / 2, screenHeight * 5 / 6 - 135, 650, 135)
                },
            };

            configs = new Dictionary<string, List<TranslateAPIConfig>>
            {
                { "Google", [new TranslateAPIConfig()] },
                { "Google2", [new TranslateAPIConfig()] },
                { "Ollama", [new OllamaConfig()] },
                { "OpenAI", [new OpenAIConfig()] },
                { "LMStudio", [new LMStudioConfig()] },
                { "OpenRouter", [new OpenRouterConfig()] },
                { "DeepL", [new DeepLConfig()] },
                { "Youdao", [new YoudaoConfig()] },
                { "Baidu", [new BaiduConfig()] },
                { "MTranServer", [new MTranServerConfig()] },
                { "LibreTranslate", [new LibreTranslateConfig()] }
            };
            configIndices = new Dictionary<string, int>
            {
                { "Google", 0 },
                { "Google2", 0 },
                { "Ollama", 0 },
                { "OpenAI", 0 },
                { "LMStudio", 0 },
                { "OpenRouter", 0 },
                { "DeepL", 0 },
                { "Youdao", 0 },
                { "Baidu", 0 },
                { "MTranServer", 0 },
                { "LibreTranslate", 0 }
            };
            AttachConfigOwners();
        }

        private void AttachConfigOwners()
        {
            foreach (var list in configs.Values)
            {
                foreach (var item in list)
                    item.Owner = this;
            }
        }

        public TranslationSettingsSnapshot CreateTranslationSnapshot()
        {
            var config = this[ApiName];
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppKey"] = config is YoudaoConfig youdaoConfigValue ? youdaoConfigValue.AppKey : string.Empty,
                ["AppId"] = config is BaiduConfig baiduConfigValue ? baiduConfigValue.AppId : string.Empty,
                ["SourceLanguage"] = config is MTranServerConfig mtranConfigValue ? mtranConfigValue.SourceLanguage : string.Empty
            };

            string apiSecret = config switch
            {
                YoudaoConfig youdaoSecretConfig => youdaoSecretConfig.AppSecret,
                BaiduConfig baiduSecretConfig => baiduSecretConfig.AppSecret,
                _ => string.Empty
            };

            var llmConfig = config as BaseLLMConfig;
            var protocol = OpenAIProtocol.ChatCompletions;
            var stream = false;
            if (config is OpenAIConfig openAIConfig)
            {
                Enum.TryParse(openAIConfig.Protocol, ignoreCase: true, out protocol);
                stream = openAIConfig.Stream;
            }

            string apiKey = config switch
            {
                OpenAIConfig openAIKeyConfig => openAIKeyConfig.ApiKey,
                OpenRouterConfig openRouterConfig => openRouterConfig.ApiKey,
                DeepLConfig deepLConfig => deepLConfig.ApiKey,
                MTranServerConfig mtranKeyConfig => mtranKeyConfig.ApiKey,
                LibreTranslateConfig libreConfig => libreConfig.ApiKey,
                _ => string.Empty
            };
            string apiUrl = config switch
            {
                OpenAIConfig openAIUrlConfig => openAIUrlConfig.ApiUrl,
                OllamaConfig ollamaUrlConfig => ollamaUrlConfig.ApiUrl,
                LMStudioConfig lmStudioConfig => lmStudioConfig.ApiUrl,
                DeepLConfig deepLUrlConfig => deepLUrlConfig.ApiUrl,
                YoudaoConfig youdaoUrlConfig => youdaoUrlConfig.ApiUrl,
                MTranServerConfig mtranUrlConfig => mtranUrlConfig.ApiUrl,
                BaiduConfig baiduUrlConfig => baiduUrlConfig.ApiUrl,
                LibreTranslateConfig libreUrlConfig => libreUrlConfig.ApiUrl,
                _ => string.Empty
            };

            return new TranslationSettingsSnapshot(
                ApiName,
                ConfigIndices.TryGetValue(ApiName, out var configIndex) ? configIndex : 0,
                TargetLanguage,
                Prompt,
                ContextAware,
                llmConfig?.ModelName ?? string.Empty,
                llmConfig?.Temperature ?? 0,
                apiKey,
                apiUrl,
                config is OllamaConfig ollamaConfig ? ollamaConfig.Keep_alive : 0,
                protocol,
                stream,
                ConfigurationVersion,
                parameters,
                apiSecret);
        }

        public static Setting Load()
        {
            string jsonPath = Path.Combine(Directory.GetCurrentDirectory(), FILENAME);
            try
            {
                return Load(jsonPath);
            }
            catch (JsonException)
            {
                string backupPath = jsonPath + ".bak";
                File.Move(jsonPath, backupPath);
                return Load(jsonPath);
            }
        }

        public static Setting Load(string jsonPath)
        {
            Setting setting;

            // Load from JSON file if it exists
            if (File.Exists(jsonPath))
            {
                using (FileStream fileStream = File.Open(jsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var options = new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Converters = { new ConfigDictConverter() }
                    };
                    setting = JsonSerializer.Deserialize<Setting>(fileStream, options) ?? new Setting();
                }
            }
            else
                setting = new Setting();

            // Ensure all required API configs are present
            foreach (string key in TranslateAPI.TRANSLATE_FUNCTIONS.Keys)
            {
                if (setting.Configs.ContainsKey(key))
                    continue;
                var configType = Type.GetType($"LiveCaptionsTranslator.models.{key}Config");
                if (configType != null && typeof(TranslateAPIConfig).IsAssignableFrom(configType))
                    setting.Configs[key] = [(TranslateAPIConfig)Activator.CreateInstance(configType)];
                else
                    setting.Configs[key] = [new TranslateAPIConfig()];
            }

            // Ensure ConfigIndices has all keys (for upgrades from older setting.json)
            foreach (string key in TranslateAPI.TRANSLATE_FUNCTIONS.Keys)
            {
                if (!setting.ConfigIndices.ContainsKey(key))
                    setting.ConfigIndices[key] = 0;
            }

            if (setting.Configs.TryGetValue("OpenAI", out var openAIConfigs))
            {
                foreach (var openAIConfig in openAIConfigs.OfType<OpenAIConfig>())
                    openAIConfig.SetApiUrlSilently(TranslateAPI.NormalizeOpenAIBaseUrl(openAIConfig.ApiUrl));
            }

            setting.AttachConfigOwners();
            return setting;
        }

        public void Save()
        {
            Save(FILENAME);
        }

        public void Save(string jsonPath)
        {
            using (FileStream fileStream = File.Open(jsonPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Converters = { new ConfigDictConverter() }
                };
                JsonSerializer.Serialize(fileStream, this, options);
            }
        }

        internal void NotifyConfigChanged(TranslateAPIConfig? changedConfig = null)
        {
            ConfigurationVersion++;
            bool affectsActive = changedConfig == null || ReferenceEquals(this[ApiName], changedConfig);
            ActiveChangeHandler?.Invoke(affectsActive);
        }

        public void OnPropertyChanged([CallerMemberName] string? propName = null)
        {
            bool affectsTranslation = propName is not (
                nameof(WindowBounds) or
                nameof(MainWindow) or
                nameof(OverlayWindow) or
                nameof(IgnoredUpdateVersion) or
                nameof(DisplaySentences) or
                nameof(MaxSyncInterval));

            if (affectsTranslation)
                ConfigurationVersion++;
            if (propName == nameof(Configs))
                AttachConfigOwners();

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
            ActiveChangeHandler?.Invoke(affectsTranslation);
        }

        public static bool IsConfigExist()
        {
            string jsonPath = Path.Combine(Directory.GetCurrentDirectory(), FILENAME);
            return File.Exists(jsonPath);
        }
    }
}