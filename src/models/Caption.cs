using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
    public class Caption : INotifyPropertyChanged
    {
        public const int MAX_CONTEXTS = 10;

        private static Caption? instance;
        private readonly object contextsLock = new();
        private readonly List<TranslationHistoryEntry> contexts = new(MAX_CONTEXTS);

        private string displayOriginalCaption = "";
        private string displayTranslatedCaption = "";
        private string overlayOriginalCaption = " ";
        private string overlayCurrentTranslation = " ";
        private string overlayNoticePrefix = " ";
        private bool isTranslationProvisional;
        private Guid? currentDisplaySessionId;
        private long? currentDisplaySentenceId;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string OriginalCaption { get; set; } = "";
        public string TranslatedCaption { get; set; } = "";
        public IReadOnlyCollection<TranslationHistoryEntry> Contexts { get { lock (contextsLock) return contexts.ToArray(); } }
        public IEnumerable<TranslationHistoryEntry> DisplayLogCards =>
            GetPreviousContexts(Translator.Setting.DisplaySentences, excludeCurrentDisplayed: true).Reverse();
        public string OverlayPreviousTranslation =>
            GetPreviousText(Translator.Setting.DisplaySentences, TextType.Translation, excludeCurrentDisplayed: true);

        public string DisplayOriginalCaption { get => displayOriginalCaption; set => Set(ref displayOriginalCaption, value); }
        public string DisplayTranslatedCaption { get => displayTranslatedCaption; set => Set(ref displayTranslatedCaption, value); }
        public string OverlayOriginalCaption { get => overlayOriginalCaption; set => Set(ref overlayOriginalCaption, value); }
        public string OverlayNoticePrefix { get => overlayNoticePrefix; set => Set(ref overlayNoticePrefix, value); }
        public string OverlayCurrentTranslation { get => overlayCurrentTranslation; set => Set(ref overlayCurrentTranslation, value); }
        public bool IsTranslationProvisional
        {
            get => isTranslationProvisional;
            set { if (isTranslationProvisional != value) Set(ref isTranslationProvisional, value); }
        }

        private Caption() { }
        public static Caption GetInstance() => instance ??= new Caption();

        private void Set<T>(ref T field, T value, [CallerMemberName] string propName = "")
        {
            field = value;
            OnPropertyChanged(propName);
        }

        private IEnumerable<TranslationHistoryEntry> ValidContextsLocked() =>
            contexts.Where(e => !string.Equals(e.TranslatedText, "N/A", StringComparison.Ordinal) &&
                !e.TranslatedText.Contains("[ERROR]", StringComparison.Ordinal) &&
                !e.TranslatedText.Contains("[WARNING]", StringComparison.Ordinal));

        public IReadOnlyList<TranslationContext> GetAwareContextSnapshot(
            int count, Guid? sessionId = null, long? beforeSentenceId = null)
        {
            if (count <= 0)
                return [];
            lock (contextsLock)
            {
                var query = ValidContextsLocked();
                if (sessionId.HasValue && beforeSentenceId.HasValue)
                    query = query.Where(e => e.SessionId != sessionId.Value || e.SentenceId < beforeSentenceId.Value);
                return query.TakeLast(count).Select(e => new TranslationContext(e.SourceText, e.TranslatedText)).ToArray();
            }
        }

        public void UpsertContext(TranslationHistoryEntry entry)
        {
            lock (contextsLock)
            {
                int index = entry.SessionId.HasValue
                    ? contexts.FindIndex(item => item.SessionId == entry.SessionId && item.SentenceId == entry.SentenceId)
                    : -1;
                if (index >= 0)
                    contexts[index] = entry;
                else if (entry.SessionId.HasValue &&
                    contexts.FindIndex(item => item.SessionId == entry.SessionId && item.SentenceId > entry.SentenceId) is int ins && ins >= 0)
                    contexts.Insert(ins, entry);
                else
                    contexts.Add(entry);

                while (contexts.Count > MAX_CONTEXTS)
                    contexts.RemoveAt(0);
            }
            NotifyHistoryChanged();
        }

        public void SetCurrentDisplaySentence(Guid? sessionId, long? sentenceId)
        {
            bool changed;
            lock (contextsLock)
            {
                changed = currentDisplaySessionId != sessionId || currentDisplaySentenceId != sentenceId;
                currentDisplaySessionId = sessionId;
                currentDisplaySentenceId = sentenceId;
            }
            if (changed)
                NotifyHistoryChanged();
        }

        public void ClearContexts()
        {
            lock (contextsLock)
            {
                contexts.Clear();
                currentDisplaySessionId = null;
                currentDisplaySentenceId = null;
            }
            NotifyHistoryChanged();
        }

        public string GetPreviousText(int count, TextType textType, bool excludeCurrentDisplayed = false)
        {
            var sb = new StringBuilder();
            foreach (var entry in GetPreviousContexts(count, excludeCurrentDisplayed))
            {
                string current = RegexPatterns.NoticePrefix().Replace(
                    textType == TextType.Caption ? entry.SourceText : entry.TranslatedText, "");
                if (current.Length == 0)
                    continue;
                if (sb.Length > 0)
                {
                    char last = sb[^1];
                    if (Array.IndexOf(TextUtil.PUNC_EOS, last) < 0)
                        sb.Append(TextUtil.isCJChar(last) ? "。" : ". ");
                    else if (!TextUtil.isCJChar(last))
                        sb.Append(' ');
                }
                sb.Append(current);
            }

            string previous = textType == TextType.Translation
                ? RegexPatterns.NoticePrefix().Replace(sb.ToString(), "")
                : sb.ToString();
            if (previous.Length > 0 && Array.IndexOf(TextUtil.PUNC_EOS, previous[^1]) < 0)
                previous += TextUtil.isCJChar(previous[^1]) ? "。" : ".";
            if (previous.Length > 0 && Encoding.UTF8.GetByteCount(previous[^1].ToString()) < 2)
                previous += " ";
            return previous;
        }

        public IEnumerable<TranslationHistoryEntry> GetPreviousContexts(int count, bool excludeCurrentDisplayed = false)
        {
            if (count <= 0)
                return [];
            lock (contextsLock)
            {
                var query = ValidContextsLocked();
                if (excludeCurrentDisplayed && currentDisplaySessionId.HasValue && currentDisplaySentenceId.HasValue)
                    query = query.Where(e => e.SessionId != currentDisplaySessionId.Value || e.SentenceId != currentDisplaySentenceId.Value);
                return query.TakeLast(count).ToArray();
            }
        }

        private void NotifyHistoryChanged()
        {
            OnPropertyChanged(nameof(DisplayLogCards));
            OnPropertyChanged(nameof(OverlayPreviousTranslation));
        }

        public void OnPropertyChanged([CallerMemberName] string propName = "") =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    public enum TextType { Caption, Translation }
}
