using System.Buffers;
using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models;

internal sealed record ReusedTranslation(TranslationRequest Request, string TranslatedText, long ElapsedMilliseconds);
internal sealed record ScheduledWork(
    IReadOnlyList<(Guid SessionId, long SentenceId)> Cancellations,
    IReadOnlyList<TranslationRequest> RequestsToStart,
    IReadOnlyList<ReusedTranslation> ReusedCompletions);

internal sealed class TranslationScheduler
{
    public static readonly TimeSpan InitialDraftDelay = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan ClauseTriggerMinInterval = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan TranslationMaxWait = TimeSpan.FromMilliseconds(1200);
    public static readonly TimeSpan PauseFinalizeDelay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan DraftStallPreemptTimeout = TimeSpan.FromMilliseconds(2500);
    public const int MaxConcurrentSentencesWithoutContext = 2;

    private static readonly ScheduledWork EmptyWork = new([], [], []);
    private static readonly SearchValues<char> ClauseSearch = SearchValues.Create(",，、;；—");
    private static readonly char[] NeutralTrailing = ".。,，、;；—".ToCharArray();

    private readonly object stateLock = new();
    private readonly Dictionary<long, PendingCaption> pending = new();
    private readonly Dictionary<long, TrackedSentence> tracked = new();
    private readonly Dictionary<long, int> displayedRevisions = new();
    private readonly Dictionary<long, ActiveRequest> activeRequests = new();
    private readonly Dictionary<long, CompletedTranslation> completed = new();
    private readonly HashSet<long> committed = new();
    private readonly List<PendingCaption> readyBuffer = new();
    private Guid sessionId = Guid.NewGuid();
    private long? currentSentenceId;

    public Guid SessionId { get { lock (stateLock) return sessionId; } }
    public bool HasPendingWork { get { lock (stateLock) return pending.Count > 0; } }

    public void ResetSession()
    {
        lock (stateLock)
        {
            sessionId = Guid.NewGuid();
            currentSentenceId = null;
            pending.Clear();
            tracked.Clear();
            displayedRevisions.Clear();
            activeRequests.Clear();
            completed.Clear();
            committed.Clear();
        }
    }

    public bool SetCurrentSentence(long sentenceId)
    {
        lock (stateLock)
        {
            bool changed = currentSentenceId != sentenceId;
            currentSentenceId = sentenceId;
            return changed;
        }
    }

    public void ScheduleSentence(CaptionSentence s, DateTimeOffset now)
    {
        lock (stateLock)
        {
            tracked[s.Id] = new(s.Id, s.Revision, s.Text, s.IsFinal);
            if (!pending.TryGetValue(s.Id, out var p))
            {
                pending[s.Id] = new(s.Id, s.Revision, s.Text, s.IsFinal, now);
                return;
            }
            if (p.Revision != s.Revision || !string.Equals(p.Text, s.Text, StringComparison.Ordinal))
            {
                p.Revision = s.Revision;
                p.Text = s.Text;
                p.LastChangedAt = now;
                p.FirstUnsentChangeAt ??= now;
            }
            if (s.IsFinal && !p.IsFinal)
            {
                p.IsFinal = true;
                p.FirstUnsentChangeAt ??= now;
            }
        }
    }

    public bool PromotePausedSentence(DateTimeOffset now)
    {
        lock (stateLock)
        {
            if (currentSentenceId is not { } id || !pending.TryGetValue(id, out var p) ||
                p.IsFinal || now - p.LastChangedAt < PauseFinalizeDelay)
                return false;
            p.IsFinal = true;
            p.FirstUnsentChangeAt ??= now;
            if (tracked.TryGetValue(id, out var t)) tracked[id] = t with { IsFinal = true };
            return true;
        }
    }

    public void RecordCompletedTranslation(TranslationRequest request, string translatedText, long elapsedMilliseconds)
    {
        if (string.IsNullOrWhiteSpace(translatedText)) return;
        lock (stateLock)
        {
            if (request.SessionId == sessionId)
                completed[request.SentenceId] = new(NormalizeNeutral(request.Text), translatedText,
                    request.Settings.ConfigurationVersion, ContextSig(request.Contexts), elapsedMilliseconds);
        }
    }

    public ScheduledWork DequeueNextWork(
        DateTimeOffset now, TimeSpan throttle, bool contextAware,
        Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
        Func<TranslationSettingsSnapshot> settingsProvider)
    {
        lock (stateLock)
        {
            if (pending.Count == 0) return EmptyWork;

            readyBuffer.Clear();
            foreach (var item in pending.Values)
                if (IsReady(item, now, throttle)) readyBuffer.Add(item);
            if (readyBuffer.Count == 0) return EmptyWork;
            if (readyBuffer.Count > 1) readyBuffer.Sort((a, b) => a.SentenceId.CompareTo(b.SentenceId));

            var cancels = new List<(Guid, long)>();
            var toStart = new List<TranslationRequest>();
            var reused = new List<ReusedTranslation>();

            if (contextAware)
            {
                var earliest = readyBuffer[0];
                if (activeRequests.Count > 0)
                {
                    long minActive = long.MaxValue;
                    foreach (long k in activeRequests.Keys) if (k < minActive) minActive = k;

                    if (earliest.SentenceId < minActive)
                    {
                        foreach (var a in activeRequests.Values)
                        {
                            cancels.Add((a.Request.SessionId, a.Request.SentenceId));
                            if (pending.TryGetValue(a.Request.SentenceId, out var ap)) ap.ContextInvalidated = true;
                        }
                        activeRequests.Clear();
                    }
                    else if (activeRequests.TryGetValue(earliest.SentenceId, out var same) && ShouldPreempt(same, earliest, now))
                    {
                        cancels.Add((same.Request.SessionId, same.Request.SentenceId));
                        activeRequests.Remove(earliest.SentenceId);
                    }
                    else return EmptyWork;
                }
                DispatchLocked(earliest, now, contextProvider, settingsProvider, toStart, reused);
            }
            else
            {
                for (int i = 0; i < readyBuffer.Count; i++)
                {
                    var c = readyBuffer[i];
                    if (!activeRequests.TryGetValue(c.SentenceId, out var a) || !ShouldPreempt(a, c, now)) continue;
                    cancels.Add((a.Request.SessionId, a.Request.SentenceId));
                    activeRequests.Remove(c.SentenceId);
                    DispatchLocked(c, now, contextProvider, settingsProvider, toStart, reused);
                }
                while (activeRequests.Count < MaxConcurrentSentencesWithoutContext)
                {
                    PendingCaption? next = null;
                    if (currentSentenceId is { } cur)
                    {
                        for (int i = 0; i < readyBuffer.Count; i++)
                        {
                            var cand = readyBuffer[i];
                            if (cand.SentenceId == cur && !activeRequests.ContainsKey(cand.SentenceId) && NeedsSubmission(cand))
                            {
                                next = cand;
                                break;
                            }
                        }
                    }
                    if (next == null)
                    {
                        for (int i = 0; i < readyBuffer.Count; i++)
                        {
                            var cand = readyBuffer[i];
                            if (!activeRequests.ContainsKey(cand.SentenceId) && NeedsSubmission(cand))
                            {
                                next = cand;
                                break;
                            }
                        }
                    }
                    if (next == null) break;
                    DispatchLocked(next, now, contextProvider, settingsProvider, toStart, reused);
                }
            }
            return cancels.Count == 0 && toStart.Count == 0 && reused.Count == 0 ? EmptyWork : new(cancels, toStart, reused);
        }
    }

    public bool IsActiveSession(TranslationRequest req) { lock (stateLock) return req.SessionId == sessionId; }

    public bool CanDisplayUpdate(TranslationRequest req, bool markAsDisplayed)
    {
        lock (stateLock)
        {
            if (req.SessionId != sessionId || currentSentenceId != req.SentenceId ||
                (displayedRevisions.TryGetValue(req.SentenceId, out var shown) && req.Revision < shown))
                return false;
            if (markAsDisplayed) displayedRevisions[req.SentenceId] = req.Revision;
            return true;
        }
    }

    public bool IsLatestRevision(TranslationRequest req)
    {
        lock (stateLock) return req.SessionId == sessionId && tracked.TryGetValue(req.SentenceId, out var t) && t.Revision == req.Revision;
    }

    public bool CanCommitFinal(TranslationRequest req) => req.IsFinal && IsLatestRevision(req);
    public bool MarkCommitted(TranslationRequest req) { lock (stateLock) return req.SessionId == sessionId && !committed.Add(req.SentenceId); }

    public void FinishRequest(TranslationRequest req)
    {
        lock (stateLock)
        {
            if (req.SessionId != sessionId) return;
            if (activeRequests.TryGetValue(req.SentenceId, out var a) &&
                a.Request.SessionId == req.SessionId && a.Request.Revision == req.Revision && a.Request.IsFinal == req.IsFinal)
                activeRequests.Remove(req.SentenceId);
            if (req.IsFinal && pending.TryGetValue(req.SentenceId, out var p) && p.Revision == req.Revision && !p.ContextInvalidated)
                pending.Remove(req.SentenceId);
        }
    }

    public IReadOnlyList<(Guid SessionId, long SentenceId)> InvalidateDependentSentences(
        Guid targetSessionId, long revisedSentenceId, int maxContexts, DateTimeOffset now)
    {
        var cancels = new List<(Guid, long)>();
        lock (stateLock)
        {
            if (targetSessionId != sessionId) return cancels;
            foreach (long id in activeRequests.Keys.Where(id => id > revisedSentenceId).ToList())
            {
                cancels.Add((activeRequests[id].Request.SessionId, id));
                activeRequests.Remove(id);
            }
            foreach (long id in completed.Keys.Where(id => id > revisedSentenceId).ToList())
                completed.Remove(id);
            foreach (var p in pending.Values)
            {
                if (p.SentenceId > revisedSentenceId && p.SubmittedRevision > 0)
                {
                    p.ContextInvalidated = true;
                    p.FirstUnsentChangeAt ??= now;
                }
            }
            foreach (var t in tracked.Values.Where(i => i.SentenceId > revisedSentenceId).OrderBy(i => i.SentenceId).Take(Math.Max(1, maxContexts)))
            {
                if (pending.TryGetValue(t.SentenceId, out var p)) { p.ContextInvalidated = true; p.FirstUnsentChangeAt ??= now; }
                else pending[t.SentenceId] = new(t.SentenceId, t.Revision, t.Text, t.IsFinal, now) { ContextInvalidated = true };
            }
        }
        return cancels;
    }

    private void DispatchLocked(
        PendingCaption c, DateTimeOffset now,
        Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
        Func<TranslationSettingsSnapshot> settingsProvider,
        List<TranslationRequest> toStart, List<ReusedTranslation> reused)
    {
        var contexts = contextProvider(sessionId, c.SentenceId);
        var settings = settingsProvider();
        var req = new TranslationRequest(sessionId, c.SentenceId, c.Revision, c.Text, c.IsFinal, contexts, settings);

        CompletedTranslation? prior = null;
        bool canReuse = c.IsFinal && !c.ContextInvalidated && completed.TryGetValue(c.SentenceId, out prior) &&
            prior.ConfigVer == settings.ConfigurationVersion &&
            string.Equals(prior.NormSource, NormalizeNeutral(c.Text), StringComparison.Ordinal) &&
            string.Equals(prior.CtxSig, ContextSig(contexts), StringComparison.Ordinal);

        c.LastSubmittedAt = now;
        c.SubmittedRevision = c.Revision;
        c.SubmittedAsFinal = c.IsFinal;
        c.ContextInvalidated = false;
        c.FirstUnsentChangeAt = null;

        if (canReuse) { reused.Add(new(req, prior!.Text, prior.ElapsedMs)); return; }
        activeRequests[c.SentenceId] = new(req, now);
        toStart.Add(req);
    }

    private static bool ShouldPreempt(ActiveRequest active, PendingCaption c, DateTimeOffset now) =>
        c.ContextInvalidated || (c.IsFinal
            ? !string.Equals(NormalizeNeutral(c.Text), NormalizeNeutral(active.Request.Text), StringComparison.Ordinal) && c.Revision > active.Request.Revision
            : c.Revision > active.Request.Revision && now - active.StartedAt >= DraftStallPreemptTimeout);

    private static bool NeedsSubmission(PendingCaption i) =>
        i.ContextInvalidated || i.SubmittedRevision < i.Revision || (i.IsFinal && !i.SubmittedAsFinal);

    private static bool IsReady(PendingCaption i, DateTimeOffset now, TimeSpan throttle)
    {
        if (!NeedsSubmission(i)) return false;
        if (i.IsFinal || i.ContextInvalidated) return true;
        if (i.LastSubmittedAt == null)
            return HasInitialContent(i.Text) || (i.FirstUnsentChangeAt is { } f && now - f >= InitialDraftDelay);
        var since = now - i.LastSubmittedAt.Value;
        if (since >= throttle) return true;
        if (since >= ClauseTriggerMinInterval && i.Text.AsSpan().TrimEnd() is { Length: > 0 } tr && ClauseSearch.Contains(tr[^1])) return true;
        return i.FirstUnsentChangeAt is { } first && now - first >= TranslationMaxWait;
    }

    private static bool HasInitialContent(string text)
    {
        int words = 0, cjk = 0;
        bool inWord = false;
        foreach (char ch in text)
        {
            if (ClauseSearch.Contains(ch) || (TextUtil.isCJChar(ch) && ++cjk >= 4)) return true;
            if (char.IsWhiteSpace(ch)) inWord = false;
            else if (!inWord && (inWord = true) && ++words >= 2) return true;
        }
        return false;
    }

    private static string NormalizeNeutral(string text) => text.Trim().TrimEnd(NeutralTrailing).Trim();

    private static string ContextSig(IReadOnlyList<TranslationContext> contexts)
    {
        if (contexts.Count == 0) return "";
        var sb = new StringBuilder(contexts.Count * 32);
        for (int i = 0; i < contexts.Count; i++)
        {
            var c = contexts[i];
            TranslationSettingsSnapshot.AppendLenPrefixed(sb, c.SourceText);
            TranslationSettingsSnapshot.AppendLenPrefixed(sb, c.TranslatedText);
        }
        return sb.ToString();
    }

    private readonly record struct TrackedSentence(long SentenceId, int Revision, string Text, bool IsFinal);
    private sealed record ActiveRequest(TranslationRequest Request, DateTimeOffset StartedAt);
    private sealed record CompletedTranslation(string NormSource, string Text, long ConfigVer, string CtxSig, long ElapsedMs);

    private sealed class PendingCaption(long sentenceId, int revision, string text, bool isFinal, DateTimeOffset now)
    {
        public long SentenceId { get; } = sentenceId;
        public int Revision { get; set; } = revision;
        public string Text { get; set; } = text;
        public bool IsFinal { get; set; } = isFinal;
        public DateTimeOffset LastChangedAt { get; set; } = now;
        public DateTimeOffset? FirstUnsentChangeAt { get; set; } = now;
        public DateTimeOffset? LastSubmittedAt { get; set; }
        public int SubmittedRevision { get; set; }
        public bool SubmittedAsFinal { get; set; }
        public bool ContextInvalidated { get; set; }
    }
}
