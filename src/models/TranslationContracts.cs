using System.Globalization;
using System.Text;

namespace LiveCaptionsTranslator.models
{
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
        public string Parameter(string name) => Parameters.TryGetValue(name, out var value) ? value : "";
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
        public string CacheKey
        {
            get
            {
                var sb = new StringBuilder();
                void Add(string v) => sb.Append(v.Length).Append(':').Append(v).Append('|');

                var s = Settings;
                Add(s.ApiName);
                Add(s.ConfigIndex.ToString(CultureInfo.InvariantCulture));
                Add(s.ConfigurationVersion.ToString(CultureInfo.InvariantCulture));
                Add(s.Protocol.ToString());
                Add(s.ApiUrl);
                Add(s.ModelName);
                Add(s.TargetLanguage);
                Add(s.Prompt);
                Add(s.ContextAware.ToString());
                Add(s.Temperature.ToString("R", CultureInfo.InvariantCulture));
                Add(s.KeepAlive.ToString(CultureInfo.InvariantCulture));
                Add(s.Stream.ToString());
                foreach (var (k, v) in s.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    Add(k);
                    Add(v);
                }
                Add(Text);
                foreach (var c in Contexts)
                {
                    Add(c.SourceText);
                    Add(c.TranslatedText);
                }
                return sb.ToString();
            }
        }
    }

    public sealed record CaptionSentence(long Id, int Revision, string Text, bool IsFinal, bool Changed);
    public sealed record CaptionSnapshot(IReadOnlyList<CaptionSentence> Sentences, bool SourceReset);
}
