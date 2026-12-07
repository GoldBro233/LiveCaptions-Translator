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

    protected void Set<T>(ref T backingField, T value, [CallerMemberName] string propName = "")
    {
        backingField = value;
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

    public string ModelName { get; set => Set(ref field, value); } = "";
    public double Temperature { get; set => Set(ref field, value); } = 1.0;
}

public class OpenAIConfig : BaseLLMConfig
{
    private string apiUrl = "";

    public string ApiKey { get; set => Set(ref field, value); } = "";
    public string ApiUrl { get => apiUrl; set => Set(ref apiUrl, value); }
    public string Protocol { get; set => Set(ref field, value); } = "ChatCompletions";
    public bool Stream { get; set => Set(ref field, value); }

    internal void SetApiUrlSilently(string value) => apiUrl = value;
}
