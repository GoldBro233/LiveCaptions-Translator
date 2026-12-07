using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

using LiveCaptionsTranslator.apis;

namespace LiveCaptionsTranslator.models;

public class Setting : INotifyPropertyChanged
{
    public static readonly string FILENAME = "setting.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new ConfigDictConverter() }
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private int maxSyncInterval = 3, numContexts = 2, displaySentences = 1;
    private bool contextAware;
    private string apiName = TranslateAPI.OpenAIApiName, targetLanguage = "zh-CN";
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
    private TranslationSettingsSnapshot? cachedSnapshot;
    private long cachedSnapshotVersion = -1;
    private readonly object saveLock = new();
    private Timer? saveTimer;
    private volatile bool savePending;

    [JsonIgnore] public long ConfigurationVersion { get; private set; }
    [JsonIgnore] internal Action<bool>? ActiveChangeHandler { get; set; }

    public int MaxSyncInterval { get => maxSyncInterval; set => Set(ref maxSyncInterval, value); }
    public int NumContexts { get => numContexts; set => Set(ref numContexts, value); }
    public int DisplaySentences { get => displaySentences; set => Set(ref displaySentences, value); }
    public bool ContextAware { get => contextAware; set => Set(ref contextAware, value); }
    public string ApiName { get => apiName; set => Set(ref apiName, value); }
    public string TargetLanguage { get => targetLanguage; set => Set(ref targetLanguage, value); }
    public string Prompt { get => prompt; set => Set(ref prompt, value); }
    public string? IgnoredUpdateVersion { get => ignoredUpdateVersion; set => Set(ref ignoredUpdateVersion, value); }
    public MainWindowState MainWindow { get => mainWindowState; set { value.Owner = this; Set(ref mainWindowState, value); } }
    public OverlayWindowState OverlayWindow { get => overlayWindowState; set { value.Owner = this; Set(ref overlayWindowState, value); } }
    public Dictionary<string, string> WindowBounds { get => windowBounds; set => Set(ref windowBounds, value); }
    [JsonInclude] public Dictionary<string, List<TranslateAPIConfig>> Configs { get => configs; set => Set(ref configs, value); }
    public Dictionary<string, int> ConfigIndices { get => configIndices; set => Set(ref configIndices, value); }

    [JsonIgnore]
    public OpenAIConfig ActiveOpenAIConfig => (OpenAIConfig)this[TranslateAPI.OpenAIApiName];

    public TranslateAPIConfig this[string key] =>
        configs.TryGetValue(key, out var list) && list.Count > 0 && configIndices.TryGetValue(key, out var idx)
            ? list[Math.Clamp(idx, 0, list.Count - 1)]
            : new OpenAIConfig();

    public Setting()
    {
        double sw = SystemParameters.PrimaryScreenWidth, sh = SystemParameters.PrimaryScreenHeight;
        windowBounds = new()
        {
            ["MainWindow"] = string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}, {3}", (sw - 775) / 2, sh * 3 / 4 - 167, 775, 167),
            ["OverlayWindow"] = string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}, {3}", (sw - 650) / 2, sh * 5 / 6 - 135, 650, 135),
        };
        configs = new() { [TranslateAPI.OpenAIApiName] = [new OpenAIConfig()] };
        configIndices = new() { [TranslateAPI.OpenAIApiName] = 0 };
        AttachConfigOwners();
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string propName = "") { field = value; OnPropertyChanged(propName); }
    private void AttachConfigOwners()
    {
        mainWindowState.Owner = this;
        overlayWindowState.Owner = this;
        foreach (var item in configs.Values.SelectMany(l => l)) item.Owner = this;
    }

    public TranslationSettingsSnapshot CreateTranslationSnapshot()
    {
        if (cachedSnapshot != null && cachedSnapshotVersion == ConfigurationVersion)
            return cachedSnapshot;

        var oai = ActiveOpenAIConfig;
        var protocol = OpenAIProtocol.ChatCompletions;
        Enum.TryParse(oai.Protocol, true, out protocol);
        cachedSnapshotVersion = ConfigurationVersion;
        return cachedSnapshot = new TranslationSettingsSnapshot(
            TranslateAPI.OpenAIApiName,
            ConfigIndices.GetValueOrDefault(TranslateAPI.OpenAIApiName),
            TargetLanguage,
            Prompt,
            ContextAware,
            oai.ModelName,
            oai.Temperature,
            oai.ApiKey,
            oai.ApiUrl,
            0,
            protocol,
            oai.Stream,
            ConfigurationVersion,
            EmptyParameters);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyParameters = new Dictionary<string, string>(0);

    public static Setting Load()
    {
        string path = Path.Combine(Directory.GetCurrentDirectory(), FILENAME);
        try { return Load(path); }
        catch (JsonException) { File.Move(path, path + ".bak"); return Load(path); }
    }

    public static Setting Load(string jsonPath)
    {
        Setting setting;
        if (File.Exists(jsonPath))
        {
            using var fs = File.Open(jsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            setting = JsonSerializer.Deserialize<Setting>(fs, JsonOptions) ?? new();
        }
        else setting = new();

        setting.apiName = TranslateAPI.OpenAIApiName;
        if (!setting.Configs.TryGetValue(TranslateAPI.OpenAIApiName, out var openAIs) || openAIs.Count == 0)
            setting.Configs[TranslateAPI.OpenAIApiName] = openAIs = [new OpenAIConfig()];
        int idx = setting.ConfigIndices.GetValueOrDefault(TranslateAPI.OpenAIApiName);
        setting.ConfigIndices = new() { [TranslateAPI.OpenAIApiName] = Math.Clamp(idx, 0, openAIs.Count - 1) };

        foreach (var c in openAIs.OfType<OpenAIConfig>())
            c.SetApiUrlSilently(TranslateAPI.NormalizeOpenAIBaseUrl(c.ApiUrl));

        setting.AttachConfigOwners();
        return setting;
    }

    public void Save() => Save(FILENAME);

    public void Save(string jsonPath)
    {
        lock (saveLock)
        {
            using var fs = File.Open(jsonPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(fs, this, JsonOptions);
        }
    }

    internal void ScheduleSave()
    {
        if (ActiveChangeHandler == null) return;
        savePending = true;
        lock (saveLock)
        {
            saveTimer ??= new Timer(_ => FlushPendingSave(), null, Timeout.Infinite, Timeout.Infinite);
            saveTimer.Change(150, Timeout.Infinite);
        }
    }

    internal void FlushPendingSave()
    {
        if (!savePending) return;
        lock (saveLock)
        {
            if (!savePending) return;
            savePending = false;
            saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            try { Save(FILENAME); }
            catch { }
        }
    }

    internal void NotifyConfigChanged(TranslateAPIConfig? changed = null)
    {
        ConfigurationVersion++;
        ActiveChangeHandler?.Invoke(changed == null || ReferenceEquals(this[TranslateAPI.OpenAIApiName], changed));
    }

    public void OnPropertyChanged([CallerMemberName] string? propName = null)
    {
        bool affects = propName is not (nameof(WindowBounds) or nameof(MainWindow) or nameof(OverlayWindow) or
            nameof(IgnoredUpdateVersion) or nameof(DisplaySentences) or nameof(MaxSyncInterval));
        if (affects) ConfigurationVersion++;
        if (propName == nameof(Configs)) AttachConfigOwners();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        ActiveChangeHandler?.Invoke(affects);
    }
}
