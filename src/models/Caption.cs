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
        private readonly Queue<TranslationHistoryEntry> contexts = new(MAX_CONTEXTS);

        private string displayOriginalCaption = string.Empty;
        private string displayTranslatedCaption = string.Empty;
        private string overlayOriginalCaption = " ";
        private string overlayCurrentTranslation = " ";
        private string overlayNoticePrefix = " ";
        private bool isTranslationProvisional;
        private Guid? currentDisplaySessionId;
        private long? currentDisplaySentenceId;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string OriginalCaption { get; set; } = string.Empty;
        public string TranslatedCaption { get; set; } = string.Empty;
        public IReadOnlyCollection<TranslationHistoryEntry> Contexts
        {
            get
            {
                lock (contextsLock)
                    return contexts.ToArray();
            }
        }

        public IEnumerable<TranslationHistoryEntry> AwareContexts =>
            GetPreviousContexts(Translator.Setting.NumContexts);
        public string AwareContextsCaption => GetPreviousText(Translator.Setting.NumContexts, TextType.Caption);
        public IEnumerable<TranslationHistoryEntry> DisplayLogCards =>
            GetPreviousContexts(Translator.Setting.DisplaySentences, excludeCurrentDisplayed: true).Reverse();

        public string DisplayOriginalCaption
        {
            get => displayOriginalCaption;
            set
            {
                displayOriginalCaption = value;
                OnPropertyChanged();
            }
        }
        public string DisplayTranslatedCaption
        {
            get => displayTranslatedCaption;
            set
            {
                displayTranslatedCaption = value;
                OnPropertyChanged();
            }
        }
        public string OverlayOriginalCaption
        {
            get => overlayOriginalCaption;
            set
            {
                overlayOriginalCaption = value;
                OnPropertyChanged();
            }
        }
        public string OverlayNoticePrefix
        {
            get => overlayNoticePrefix;
            set
            {
                overlayNoticePrefix = value;
                OnPropertyChanged();
            }
        }
        public string OverlayCurrentTranslation
        {
            get => overlayCurrentTranslation;
            set
            {
                overlayCurrentTranslation = value;
                OnPropertyChanged();
            }
        }
        public bool IsTranslationProvisional
        {
            get => isTranslationProvisional;
            set
            {
                if (isTranslationProvisional == value)
                    return;
                isTranslationProvisional = value;
                OnPropertyChanged();
            }
        }
        public string OverlayPreviousTranslation =>
            GetPreviousText(Translator.Setting.DisplaySentences, TextType.Translation, excludeCurrentDisplayed: true);

        private Caption()
        {
        }

        public static Caption GetInstance()
        {
            return instance ??= new Caption();
        }

        public IReadOnlyList<TranslationContext> GetAwareContextSnapshot(
            int count,
            Guid? sessionId = null,
            long? beforeSentenceId = null)
        {
            if (count <= 0)
                return Array.Empty<TranslationContext>();

            lock (contextsLock)
            {
                IEnumerable<TranslationHistoryEntry> query = contexts
                    .Where(entry => !string.Equals(entry.TranslatedText, "N/A", StringComparison.Ordinal) &&
                                    !entry.TranslatedText.Contains("[ERROR]", StringComparison.Ordinal) &&
                                    !entry.TranslatedText.Contains("[WARNING]", StringComparison.Ordinal));

                if (sessionId.HasValue && beforeSentenceId.HasValue)
                {
                    query = query.Where(entry =>
                        entry.SessionId != sessionId.Value || entry.SentenceId < beforeSentenceId.Value);
                }

                return query
                    .TakeLast(count)
                    .Select(entry => new TranslationContext(entry.SourceText, entry.TranslatedText))
                    .ToArray();
            }
        }

        public void UpsertContext(TranslationHistoryEntry entry)
        {
            lock (contextsLock)
            {
                var items = contexts.ToList();
                int index = entry.SessionId.HasValue
                    ? items.FindIndex(item => item.SessionId == entry.SessionId && item.SentenceId == entry.SentenceId)
                    : -1;
                if (index >= 0)
                {
                    items[index] = entry;
                }
                else if (entry.SessionId.HasValue)
                {
                    int insertIndex = items.FindIndex(item =>
                        item.SessionId == entry.SessionId && item.SentenceId > entry.SentenceId);
                    if (insertIndex >= 0)
                        items.Insert(insertIndex, entry);
                    else
                        items.Add(entry);
                }
                else
                {
                    items.Add(entry);
                }

                while (items.Count > MAX_CONTEXTS)
                    items.RemoveAt(0);
                contexts.Clear();
                foreach (var item in items)
                    contexts.Enqueue(item);
            }

            OnPropertyChanged(nameof(DisplayLogCards));
            OnPropertyChanged(nameof(OverlayPreviousTranslation));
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
            {
                OnPropertyChanged(nameof(DisplayLogCards));
                OnPropertyChanged(nameof(OverlayPreviousTranslation));
            }
        }

        public void ClearContexts()
        {
            lock (contextsLock)
            {
                contexts.Clear();
                currentDisplaySessionId = null;
                currentDisplaySentenceId = null;
            }
            OnPropertyChanged(nameof(DisplayLogCards));
            OnPropertyChanged(nameof(OverlayPreviousTranslation));
        }

        public string GetPreviousText(int count, TextType textType, bool excludeCurrentDisplayed = false)
        {
            var entries = GetPreviousContexts(count, excludeCurrentDisplayed).ToList();
            if (entries.Count == 0)
                return string.Empty;

            string previous = string.Empty;
            foreach (var entry in entries)
            {
                string current = textType == TextType.Caption ? entry.SourceText : entry.TranslatedText;
                current = RegexPatterns.NoticePrefix().Replace(current, "");
                if (string.IsNullOrEmpty(current))
                    continue;
                if (!string.IsNullOrEmpty(previous))
                {
                    if (Array.IndexOf(TextUtil.PUNC_EOS, previous[^1]) == -1)
                        previous += TextUtil.isCJChar(previous[^1]) ? "。" : ". ";
                    else if (!TextUtil.isCJChar(previous[^1]))
                        previous += " ";
                }
                previous += current;
            }

            if (textType == TextType.Translation)
                previous = RegexPatterns.NoticePrefix().Replace(previous, "");
            if (!string.IsNullOrEmpty(previous) && Array.IndexOf(TextUtil.PUNC_EOS, previous[^1]) == -1)
                previous += TextUtil.isCJChar(previous[^1]) ? "。" : ".";
            if (!string.IsNullOrEmpty(previous) && Encoding.UTF8.GetByteCount(previous[^1].ToString()) < 2)
                previous += " ";
            return previous;
        }

        public IEnumerable<TranslationHistoryEntry> GetPreviousContexts(int count, bool excludeCurrentDisplayed = false)
        {
            if (count <= 0)
                return [];
            lock (contextsLock)
            {
                IEnumerable<TranslationHistoryEntry> query = contexts
                    .Where(entry => !string.Equals(entry.TranslatedText, "N/A", StringComparison.Ordinal) &&
                                    !entry.TranslatedText.Contains("[ERROR]", StringComparison.Ordinal) &&
                                    !entry.TranslatedText.Contains("[WARNING]", StringComparison.Ordinal));

                if (excludeCurrentDisplayed &&
                    currentDisplaySessionId.HasValue &&
                    currentDisplaySentenceId.HasValue)
                {
                    query = query.Where(entry =>
                        entry.SessionId != currentDisplaySessionId.Value ||
                        entry.SentenceId != currentDisplaySentenceId.Value);
                }

                return query
                    .TakeLast(count)
                    .ToArray();
            }
        }

        public void OnPropertyChanged([CallerMemberName] string propName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }
    }

    public enum TextType
    {
        Caption,
        Translation
    }
}
