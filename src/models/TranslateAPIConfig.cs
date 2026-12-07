using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace LiveCaptionsTranslator.models;

public class TranslateAPIConfig : INotifyPropertyChanged
{
    public static readonly string[] DefaultLanguageCodes =
        ["zh-CN", "zh-TW", "en-US", "en-GB", "ja-JP", "ko-KR", "fr-FR", "th-TH", "ru-RU", "es-ES", "pt-BR", "tr-TR", "ar-SA"];

    [JsonIgnore]
    public static Dictionary<string, string> SupportedLanguages =>
        DefaultLanguageCodes.ToDictionary(k => k, k => k);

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

public class OpenAIConfig : BaseLLMConfig
{
    private string apiKey = "", apiUrl = "", protocol = "ChatCompletions";
    private bool stream;

    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    public string Protocol { get => protocol; set => Set(ref protocol, value); }
    public bool Stream { get => stream; set => Set(ref stream, value); }

    internal void SetApiUrlSilently(string value) => apiUrl = value;
}
