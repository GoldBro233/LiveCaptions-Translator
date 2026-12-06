using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace LiveCaptionsTranslator.models;

internal interface IHasApiKey { string ApiKey { get; } }
internal interface IHasApiUrl { string ApiUrl { get; } }
internal interface IHasAppSecret { string AppSecret { get; } }

public class TranslateAPIConfig : INotifyPropertyChanged
{
    private static readonly string[] DefaultKeys =
        ["zh-CN", "zh-TW", "en-US", "en-GB", "ja-JP", "ko-KR", "fr-FR", "th-TH", "ru-RU", "es-ES", "pt-BR", "tr-TR", "ar-SA"];

    [JsonIgnore]
    public static Dictionary<string, string> SupportedLanguages => MapLanguages(DefaultKeys);

    protected static Dictionary<string, string> MapLanguages(string[] values) =>
        DefaultKeys.Zip(values).ToDictionary(p => p.First, p => p.Second);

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
    public class Message { public string role { get; set; } = ""; public string content { get; set; } = ""; }

    private string modelName = "";
    private double temperature = 1.0;

    public string ModelName { get => modelName; set => Set(ref modelName, value); }
    public double Temperature { get => temperature; set => Set(ref temperature, value); }
}

public class OllamaConfig : BaseLLMConfig, IHasApiUrl
{
    private string apiUrl = "http://localhost:11434";
    private int keepAlive = 600;
    public int Keep_alive { get => keepAlive; set => Set(ref keepAlive, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}

public class OpenAIConfig : BaseLLMConfig, IHasApiKey, IHasApiUrl
{
    private string apiKey = "", apiUrl = "", protocol = "ChatCompletions";
    private bool stream;

    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    public string Protocol { get => protocol; set => Set(ref protocol, value); }
    public bool Stream { get => stream; set => Set(ref stream, value); }
    internal void SetApiUrlSilently(string value) => apiUrl = value;
}

public class OpenRouterConfig : BaseLLMConfig, IHasApiKey
{
    private string apiKey = "";
    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
}

public class LMStudioConfig : BaseLLMConfig, IHasApiUrl
{
    private string apiUrl = "http://localhost:1234/api/v1";
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}

public class DeepLConfig : TranslateAPIConfig, IHasApiKey, IHasApiUrl
{
    [JsonIgnore]
    public new static Dictionary<string, string> SupportedLanguages =>
        MapLanguages(["ZH-HANS", "ZH-HANT", "EN-US", "EN-GB", "JA", "KO", "FR", "TH", "RU", "ES", "PT-BR", "TR", "AR"]);

    private string apiKey = "", apiUrl = "https://api.deepl.com/v2/translate";
    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}

public class YoudaoConfig : TranslateAPIConfig, IHasApiUrl, IHasAppSecret
{
    [JsonIgnore]
    public new static Dictionary<string, string> SupportedLanguages =>
        MapLanguages(["zh-CHS", "zh-CHT", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

    private string appKey = "", appSecret = "", apiUrl = "https://openapi.youdao.com/api";
    public string AppKey { get => appKey; set => Set(ref appKey, value); }
    public string AppSecret { get => appSecret; set => Set(ref appSecret, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}

public class MTranServerConfig : TranslateAPIConfig, IHasApiKey, IHasApiUrl
{
    [JsonIgnore]
    public new static Dictionary<string, string> SupportedLanguages =>
        MapLanguages(["zh", "zh", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

    private string apiKey = "", apiUrl = "http://localhost:8989/translate", sourceLanguage = "en";
    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    public string SourceLanguage { get => sourceLanguage; set => Set(ref sourceLanguage, value); }
}

public class BaiduConfig : TranslateAPIConfig, IHasApiUrl, IHasAppSecret
{
    [JsonIgnore]
    public new static Dictionary<string, string> SupportedLanguages =>
        MapLanguages(["zh", "cht", "en", "en", "jp", "kor", "fra", "th", "ru", "spa", "pt", "tr", "ara"]);

    private string appId = "", appSecret = "", apiUrl = "https://fanyi-api.baidu.com/api/trans/vip/translate";
    public string AppId { get => appId; set => Set(ref appId, value); }
    public string AppSecret { get => appSecret; set => Set(ref appSecret, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}

public class LibreTranslateConfig : TranslateAPIConfig, IHasApiKey, IHasApiUrl
{
    [JsonIgnore]
    public new static Dictionary<string, string> SupportedLanguages =>
        MapLanguages(["zh", "zh", "en", "en", "ja", "ko", "fr", "th", "ru", "es", "pt", "tr", "ar"]);

    private string apiKey = "", apiUrl = "http://localhost:5000/translate";
    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
}
