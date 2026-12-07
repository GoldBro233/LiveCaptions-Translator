using System.Globalization;
using System.Text;

namespace LiveCaptionsTranslator.models;

public enum OpenAIProtocol { ChatCompletions, Responses }
public enum TranslationUpdateKind { Text, Completed, Failed, Incomplete }

public sealed record TranslationUpdate(TranslationUpdateKind Kind, string Text = "", string? Error = null);
public sealed record TranslationContext(string SourceText, string TranslatedText);

public sealed record TranslationSettingsSnapshot(
    string ApiName,
    int ConfigIndex,
    string TargetLanguage,
    string Prompt,
    bool ContextAware,
    string ModelName,
    double Temperature,
    string ApiKey,
    string ApiUrl,
    int KeepAlive,
    OpenAIProtocol Protocol,
    bool Stream,
    long ConfigurationVersion,
    IReadOnlyDictionary<string, string> Parameters,
    string ApiSecret = "")
{
    private string? cacheKeyPrefix;
    private string? formattedPrompt;

    public string Parameter(string name) => Parameters.TryGetValue(name, out var value) ? value : "";

    internal string CacheKeyPrefix => cacheKeyPrefix ??= BuildPrefix();

    internal string FormattedPrompt => formattedPrompt ??= FormatPromptCore();

    private string FormatPromptCore()
    {
        try { return string.Format(Prompt, TargetLanguage); }
        catch (FormatException) { return Prompt; }
    }

    private string BuildPrefix()
    {
        var sb = new StringBuilder(128);
        AppendLenPrefixed(sb, ApiName);
        AppendLenPrefixed(sb, ConfigIndex.ToString(CultureInfo.InvariantCulture));
        AppendLenPrefixed(sb, ConfigurationVersion.ToString(CultureInfo.InvariantCulture));
        AppendLenPrefixed(sb, Protocol.ToString());
        AppendLenPrefixed(sb, ApiUrl);
        AppendLenPrefixed(sb, ModelName);
        AppendLenPrefixed(sb, TargetLanguage);
        AppendLenPrefixed(sb, Prompt);
        AppendLenPrefixed(sb, ContextAware.ToString());
        AppendLenPrefixed(sb, Temperature.ToString("R", CultureInfo.InvariantCulture));
        AppendLenPrefixed(sb, KeepAlive.ToString(CultureInfo.InvariantCulture));
        AppendLenPrefixed(sb, Stream.ToString());
        if (Parameters.Count > 0)
        {
            foreach (var (k, v) in Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                AppendLenPrefixed(sb, k);
                AppendLenPrefixed(sb, v);
            }
        }
        return sb.ToString();
    }

    internal static void AppendLenPrefixed(StringBuilder sb, string v) =>
        sb.Append(v.Length).Append(':').Append(v).Append('|');
}

public sealed record TranslationRequest(
    Guid SessionId,
    long SentenceId,
    int Revision,
    string Text,
    bool IsFinal,
    IReadOnlyList<TranslationContext> Contexts,
    TranslationSettingsSnapshot Settings)
{
    private string? cacheKey;

    public string CacheKey => cacheKey ??= BuildCacheKey();

    private string BuildCacheKey()
    {
        string prefix = Settings.CacheKeyPrefix;
        var sb = new StringBuilder(prefix.Length + Text.Length + Contexts.Count * 32 + 16);
        sb.Append(prefix);
        TranslationSettingsSnapshot.AppendLenPrefixed(sb, Text);
        for (int i = 0; i < Contexts.Count; i++)
        {
            var c = Contexts[i];
            TranslationSettingsSnapshot.AppendLenPrefixed(sb, c.SourceText);
            TranslationSettingsSnapshot.AppendLenPrefixed(sb, c.TranslatedText);
        }
        return sb.ToString();
    }
}

public sealed record CaptionSentence(long Id, int Revision, string Text, bool IsFinal, bool Changed);
public sealed record CaptionSnapshot(IReadOnlyList<CaptionSentence> Sentences, bool SourceReset);
