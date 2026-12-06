using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace LiveCaptionsTranslator.models
{
    public class TranslateAPIConfig : INotifyPropertyChanged
    {
        private static readonly string[] DefaultLanguageKeys =
            ["zh-CN", "zh-TW", "en-US", "en-GB", "ja-JP", "ko-KR", "fr-FR", "th-TH", "ru-RU", "es-ES", "pt-BR", "tr-TR", "ar-SA"];

        [JsonIgnore]
        public static Dictionary<string, string> SupportedLanguages => MapLanguages(DefaultLanguageKeys);

        protected static Dictionary<string, string> MapLanguages(string[] values) =>
            DefaultLanguageKeys.Zip(values).ToDictionary(p => p.First, p => p.Second);

        [JsonIgnore]
        internal Setting? Owner { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void Set<T>(ref T field, T value, [CallerMemberName] string propName = "")
        {
            field = value;
            OnPropertyChanged(propName);
        }

        public void OnPropertyChanged([CallerMemberName] string propName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
            Owner?.NotifyConfigChanged(this);
        }

        internal static TranslateAPIConfig CreateDefault(string apiName) => apiName switch
        {
            "Ollama" => new OllamaConfig(),
            "OpenAI" => new OpenAIConfig(),
            "LMStudio" => new LMStudioConfig(),
            "OpenRouter" => new OpenRouterConfig(),
            "DeepL" => new DeepLConfig(),
            "Youdao" => new YoudaoConfig(),
            "Baidu" => new BaiduConfig(),
            "MTranServer" => new MTranServerConfig(),
            "LibreTranslate" => new LibreTranslateConfig(),
            _ => new TranslateAPIConfig()
        };
    }

    public class BaseLLMConfig : TranslateAPIConfig
    {
        public class Message
        {
            public string role { get; set; } = "";
            public string content { get; set; } = "";
        }

        private string modelName = "";
        private double temperature = 1.0;

        public string ModelName { get => modelName; set => Set(ref modelName, value); }
        public double Temperature { get => temperature; set => Set(ref temperature, value); }
    }

    public class OllamaConfig : BaseLLMConfig
    {
        public class Response { public Message? message { get; set; } }

        private string apiUrl = "http://localhost:11434";
        private int keepAlive = 600;

        public int Keep_alive { get => keepAlive; set => Set(ref keepAlive, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }

    public class OpenAIConfig : BaseLLMConfig
    {
        private string apiKey = "";
        private string apiUrl = "";
        private string protocol = "ChatCompletions";
        private bool stream;

        public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
        public string Protocol { get => protocol; set => Set(ref protocol, value); }
        public bool Stream { get => stream; set => Set(ref stream, value); }

        internal void SetApiUrlSilently(string value) => apiUrl = value;
    }

    public class OpenRouterConfig : BaseLLMConfig
    {
        private string apiKey = "";
        public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    }

    public class LMStudioConfig : BaseLLMConfig
    {
        private string apiUrl = "http://localhost:1234/api/v1";
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }

    public class DeepLConfig : TranslateAPIConfig
    {
        [JsonIgnore]
        public new static Dictionary<string, string> SupportedLanguages =>
            MapLanguages(["ZH-HANS", "ZH-HANT", "EN-US", "EN-GB", "JA", "KO", "FR", "TH", "RU", "ES", "PT-BR", "TR", "AR"]);

        private string apiKey = "";
        private string apiUrl = "https://api.deepl.com/v2/translate";

        public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }

    public class YoudaoConfig : TranslateAPIConfig
    {
        public class TranslationResult
        {
            public string? errorCode { get; set; }
            public List<string>? translation { get; set; }
        }

        [JsonIgnore]
        public new static Dictionary<string, string> SupportedLanguages =>
            MapLanguages(["zh-CHS", "zh-CHT", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

        private string appKey = "";
        private string appSecret = "";
        private string apiUrl = "https://openapi.youdao.com/api";

        public string AppKey { get => appKey; set => Set(ref appKey, value); }
        public string AppSecret { get => appSecret; set => Set(ref appSecret, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }

    public class MTranServerConfig : TranslateAPIConfig
    {
        public class Response { public string? result { get; set; } }

        [JsonIgnore]
        public new static Dictionary<string, string> SupportedLanguages =>
            MapLanguages(["zh", "zh", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

        private string apiKey = "";
        private string apiUrl = "http://localhost:8989/translate";
        private string sourceLanguage = "en";

        public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
        public string SourceLanguage { get => sourceLanguage; set => Set(ref sourceLanguage, value); }
    }

    public class BaiduConfig : TranslateAPIConfig
    {
        public class TransResult { public string? dst { get; set; } }
        public class TranslationResult
        {
            public string? error_code { get; set; }
            public List<TransResult>? trans_result { get; set; }
        }

        [JsonIgnore]
        public new static Dictionary<string, string> SupportedLanguages =>
            MapLanguages(["zh", "cht", "en", "en", "jp", "kor", "fra", "th", "ru", "spa", "pt", "tr", "ara"]);

        private string appId = "";
        private string appSecret = "";
        private string apiUrl = "https://fanyi-api.baidu.com/api/trans/vip/translate";

        public string AppId { get => appId; set => Set(ref appId, value); }
        public string AppSecret { get => appSecret; set => Set(ref appSecret, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }

    public class LibreTranslateConfig : TranslateAPIConfig
    {
        public class Response { public string? translatedText { get; set; } }

        [JsonIgnore]
        public new static Dictionary<string, string> SupportedLanguages =>
            MapLanguages(["zh", "zh", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

        private string apiKey = "";
        private string apiUrl = "http://localhost:5000/translate";

        public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
        public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    }
}
