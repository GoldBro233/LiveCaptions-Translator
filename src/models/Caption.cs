using System.Buffers;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models;

public class Caption : INotifyPropertyChanged
{
    public const int MAX_CONTEXTS = 10;

    private static readonly SearchValues<string> ErrorMarkers = SearchValues.Create(["[ERROR]", "[WARNING]"], StringComparison.Ordinal);
    private static readonly SearchValues<char> SoftOrTerminalEnd = SearchValues.Create(".?!。？！,，、;；:：…—–");
    private static readonly SearchValues<char> ClosingWrappers = SearchValues.Create("\"”’'」』》）)]");
    private static Caption? instance;
    private readonly Lock contextsLock = new();
    private readonly List<TranslationHistoryEntry> contexts = new(MAX_CONTEXTS);

    private Guid? currentDisplaySessionId;
    private long? currentDisplaySentenceId;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string OriginalCaption { get; set; } = "";
    public string TranslatedCaption { get; set; } = "";
    public IReadOnlyCollection<TranslationHistoryEntry> Contexts { get { lock (contextsLock) return contexts.ToArray(); } }
    public IEnumerable<TranslationHistoryEntry> DisplayLogCards =>
        GetPreviousContexts(Translator.Setting.DisplaySentences, excludeCurrentDisplayed: true).Reverse();
    public string OverlayPreviousTranslation =>
        ComputeOverlayTranslationParts(Translator.Setting.DisplaySentences).Previous;
    public string OverlayDisplayCurrentTranslation =>
        ComputeOverlayTranslationParts(Translator.Setting.DisplaySentences).Current;

    public string DisplayOriginalCaption { get; set => Set(ref field, value); } = "";
    public string DisplayTranslatedCaption { get; set => Set(ref field, value); } = "";
    public string OverlayOriginalCaption { get; set => Set(ref field, value); } = " ";
    public string OverlayPreviousOriginal { get; set => Set(ref field, value); } = "";
    public string OverlayCurrentOriginal { get; set => Set(ref field, value); } = " ";
    public string OverlayNoticePrefix { get; set => Set(ref field, value); } = "";
    public string OverlayCurrentTranslation
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged();
            NotifyOverlayChanged();
        }
    } = " ";
    public bool IsTranslationProvisional
    {
        get;
        set { if (field != value) Set(ref field, value); }
    }

    private Caption() { }
    public static Caption GetInstance() => instance ??= new Caption();

    private void Set<T>(ref T backingField, T value, [CallerMemberName] string propName = "")
    {
        backingField = value;
        OnPropertyChanged(propName);
    }

    private IEnumerable<TranslationHistoryEntry> ValidContextsLocked() =>
        contexts.Where(e => !string.Equals(e.TranslatedText, "N/A", StringComparison.Ordinal) &&
            e.TranslatedText.AsSpan().IndexOfAny(ErrorMarkers) < 0);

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

    public string GetPreviousText(int count, TextType textType, bool excludeCurrentDisplayed = false) =>
        FormatEntriesText(GetPreviousContexts(count, excludeCurrentDisplayed), textType);

    public (string Previous, string Current) ComputeOverlayTranslationParts(int displaySentences)
    {
        string live = OverlayCurrentTranslation.Trim();
        if (live.Length > 0)
        {
            string prevFromCtx = GetPreviousText(displaySentences, TextType.Translation, excludeCurrentDisplayed: true);
            var (earlierOfLive, lastOfLive) = SplitLastSentence(live);
            return (CombineTranslationPrefix(prevFromCtx, earlierOfLive), lastOfLive);
        }

        var recent = GetPreviousContexts(displaySentences, excludeCurrentDisplayed: true).ToArray();
        if (recent.Length == 0)
            return ("", "");

        string prevFromEarlier = recent.Length > 1
            ? FormatEntriesText(recent[..^1], TextType.Translation)
            : "";
        string latestText = RegexPatterns.NoticePrefix().Replace(recent[^1].TranslatedText, "").Trim();
        var (earlierOfLatest, lastOfLatest) = SplitLastSentence(latestText);
        return (CombineTranslationPrefix(prevFromEarlier, earlierOfLatest), lastOfLatest);
    }

    internal static (string Earlier, string Last) SplitLastSentence(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ("", "");
        var ranges = new List<(int Start, int Length)>(4);
        CaptionSentenceTracker.SplitHardSentenceRanges(text.AsSpan(), ranges);
        if (ranges.Count <= 1)
            return ("", text.Trim());

        var (lastStart, lastLen) = ranges[^1];
        string earlier = text[..lastStart].TrimEnd();
        string last = text.Substring(lastStart, lastLen);
        if (earlier.Length > 0 && earlier[^1] < 0x80)
            earlier += " ";
        return (earlier, last);
    }

    private static string CombineTranslationPrefix(string a, string b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        return a + b;
    }

    private static string FormatEntriesText(IEnumerable<TranslationHistoryEntry> entries, TextType textType)
    {
        var sb = new StringBuilder();
        string lastSentence = "";
        foreach (var entry in entries)
        {
            string current = RegexPatterns.NoticePrefix().Replace(
                textType == TextType.Caption ? entry.SourceText : entry.TranslatedText, "").Trim();
            if (current.Length == 0)
                continue;
            if (sb.Length > 0)
                AppendBoundary(sb, lastSentence);
            sb.Append(current);
            lastSentence = current;
        }

        if (sb.Length == 0)
            return "";

        AppendBoundary(sb, lastSentence);
        string previous = sb.ToString();
        return textType == TextType.Translation
            ? RegexPatterns.NoticePrefix().Replace(previous, "")
            : previous;
    }

    private static bool ContainsCjk(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
            if (TextUtil.isCJChar(text[i])) return true;
        return false;
    }

    private static void AppendBoundary(StringBuilder sb, ReadOnlySpan<char> lastSentence)
    {
        int idx = sb.Length - 1;
        while (idx > 0 && ClosingWrappers.Contains(sb[idx])) idx--;
        char effectiveLast = sb[idx];
        bool isCjk = ContainsCjk(lastSentence);

        if (!SoftOrTerminalEnd.Contains(effectiveLast))
            sb.Append(isCjk ? '。' : '.');

        if (!isCjk && sb[^1] < 0x80)
            sb.Append(' ');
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

    public void NotifyOverlayChanged()
    {
        OnPropertyChanged(nameof(OverlayPreviousTranslation));
        OnPropertyChanged(nameof(OverlayDisplayCurrentTranslation));
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(DisplayLogCards));
        NotifyOverlayChanged();
    }

    public void OnPropertyChanged([CallerMemberName] string propName = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}

public enum TextType { Caption, Translation }
