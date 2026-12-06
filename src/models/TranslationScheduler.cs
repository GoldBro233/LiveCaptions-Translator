using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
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

        private static readonly char[] ClausePunctuation = ",，、;；—".ToCharArray();
        private static readonly char[] NeutralTrailingPunctuation = ".。,，、;；—".ToCharArray();

        private readonly object stateLock = new();
        private readonly Dictionary<long, PendingCaption> pending = new();
        private readonly Dictionary<long, TrackedSentence> tracked = new();
        private readonly Dictionary<long, int> displayedRevisions = new();
        private readonly Dictionary<long, ActiveRequest> activeRequests = new();
        private readonly Dictionary<long, CompletedTranslation> completedTranslations = new();
        private readonly HashSet<long> committedSentences = new();

        private Guid sessionId = Guid.NewGuid();
        private long? currentSentenceId;

        public Guid SessionId { get { lock (stateLock) return sessionId; } }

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
                completedTranslations.Clear();
                committedSentences.Clear();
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
                tracked[s.Id] = new TrackedSentence(s.Id, s.Revision, s.Text, s.IsFinal);
                if (pending.TryGetValue(s.Id, out var existing))
                {
                    if (existing.Revision != s.Revision || !string.Equals(existing.Text, s.Text, StringComparison.Ordinal))
                    {
                        existing.Revision = s.Revision;
                        existing.Text = s.Text;
                        existing.LastChangedAt = now;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                    if (s.IsFinal && !existing.IsFinal)
                    {
                        existing.IsFinal = true;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                }
                else
                {
                    pending[s.Id] = new PendingCaption(s.Id, s.Revision, s.Text, s.IsFinal, now);
                }
            }
        }

        public bool PromotePausedSentence(DateTimeOffset now)
        {
            lock (stateLock)
            {
                if (!currentSentenceId.HasValue || !pending.TryGetValue(currentSentenceId.Value, out var item) ||
                    item.IsFinal || now - item.LastChangedAt < PauseFinalizeDelay)
                    return false;

                item.IsFinal = true;
                item.FirstUnsentChangeAt ??= now;
                if (tracked.TryGetValue(item.SentenceId, out var t))
                    tracked[item.SentenceId] = t with { IsFinal = true };
                return true;
            }
        }

        public void RecordCompletedTranslation(TranslationRequest request, string translatedText, long elapsedMilliseconds)
        {
            if (string.IsNullOrWhiteSpace(translatedText))
                return;
            lock (stateLock)
            {
                if (request.SessionId == sessionId)
                {
                    completedTranslations[request.SentenceId] = new(
                        NormalizeNeutral(request.Text), translatedText,
                        request.Settings.ConfigurationVersion, BuildContextSignature(request.Contexts), elapsedMilliseconds);
                }
            }
        }

        public ScheduledWork DequeueNextWork(
            DateTimeOffset now,
            TimeSpan throttle,
            bool contextAware,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider)
        {
            var cancellations = new List<(Guid, long)>();
            var toStart = new List<TranslationRequest>();
            var reused = new List<ReusedTranslation>();

            lock (stateLock)
            {
                var ready = pending.Values.Where(item => IsReady(item, now, throttle)).OrderBy(item => item.SentenceId).ToList();
                if (ready.Count == 0)
                    return new(cancellations, toStart, reused);

                if (contextAware)
                {
                    var earliest = ready[0];
                    if (activeRequests.Count > 0)
                    {
                        if (earliest.SentenceId < activeRequests.Keys.Min())
                        {
                            foreach (var active in activeRequests.Values)
                            {
                                cancellations.Add((active.Request.SessionId, active.Request.SentenceId));
                                if (pending.TryGetValue(active.Request.SentenceId, out var ap))
                                    ap.ContextInvalidated = true;
                            }
                            activeRequests.Clear();
                        }
                        else if (activeRequests.TryGetValue(earliest.SentenceId, out var same) && ShouldPreempt(same, earliest, now))
                        {
                            cancellations.Add((same.Request.SessionId, same.Request.SentenceId));
                            activeRequests.Remove(earliest.SentenceId);
                        }
                        else
                        {
                            return new(cancellations, toStart, reused);
                        }
                    }
                    DispatchLocked(earliest, now, contextProvider, settingsProvider, toStart, reused);
                }
                else
                {
                    foreach (var c in ready)
                    {
                        if (!activeRequests.TryGetValue(c.SentenceId, out var active) || !ShouldPreempt(active, c, now))
                            continue;
                        cancellations.Add((active.Request.SessionId, active.Request.SentenceId));
                        activeRequests.Remove(c.SentenceId);
                        DispatchLocked(c, now, contextProvider, settingsProvider, toStart, reused);
                    }

                    while (activeRequests.Count < MaxConcurrentSentencesWithoutContext)
                    {
                        var next = (currentSentenceId.HasValue
                            ? ready.FirstOrDefault(i => i.SentenceId == currentSentenceId.Value && !activeRequests.ContainsKey(i.SentenceId) && NeedsSubmission(i))
                            : null) ?? ready.FirstOrDefault(i => !activeRequests.ContainsKey(i.SentenceId) && NeedsSubmission(i));
                        if (next == null)
                            break;
                        DispatchLocked(next, now, contextProvider, settingsProvider, toStart, reused);
                    }
                }
            }
            return new(cancellations, toStart, reused);
        }

        public bool IsActiveSession(TranslationRequest req) { lock (stateLock) return req.SessionId == sessionId; }

        public bool CanDisplayUpdate(TranslationRequest req, bool markAsDisplayed)
        {
            lock (stateLock)
            {
                if (req.SessionId != sessionId || currentSentenceId != req.SentenceId)
                    return false;
                if (displayedRevisions.TryGetValue(req.SentenceId, out var shown) && req.Revision < shown)
                    return false;
                if (markAsDisplayed)
                    displayedRevisions[req.SentenceId] = req.Revision;
                return true;
            }
        }

        public bool IsLatestRevision(TranslationRequest req)
        {
            lock (stateLock)
                return req.SessionId == sessionId && tracked.TryGetValue(req.SentenceId, out var t) && t.Revision == req.Revision;
        }

        public bool CanCommitFinal(TranslationRequest req) => req.IsFinal && IsLatestRevision(req);

        public bool MarkCommitted(TranslationRequest req)
        {
            lock (stateLock)
                return req.SessionId == sessionId && !committedSentences.Add(req.SentenceId);
        }

        public void FinishRequest(TranslationRequest req)
        {
            lock (stateLock)
            {
                if (req.SessionId != sessionId)
                    return;
                if (activeRequests.TryGetValue(req.SentenceId, out var active) &&
                    active.Request.SessionId == req.SessionId &&
                    active.Request.Revision == req.Revision &&
                    active.Request.IsFinal == req.IsFinal)
                    activeRequests.Remove(req.SentenceId);

                if (req.IsFinal && pending.TryGetValue(req.SentenceId, out var item) &&
                    item.Revision == req.Revision && !item.ContextInvalidated)
                    pending.Remove(req.SentenceId);
            }
        }

        public IReadOnlyList<(Guid SessionId, long SentenceId)> InvalidateDependentSentences(
            Guid targetSessionId, long revisedSentenceId, int maxContexts, DateTimeOffset now)
        {
            var cancellations = new List<(Guid, long)>();
            lock (stateLock)
            {
                if (targetSessionId != sessionId)
                    return cancellations;

                foreach (long id in activeRequests.Keys.Where(id => id > revisedSentenceId).ToList())
                {
                    cancellations.Add((activeRequests[id].Request.SessionId, id));
                    activeRequests.Remove(id);
                }
                foreach (long id in completedTranslations.Keys.Where(id => id > revisedSentenceId).ToList())
                    completedTranslations.Remove(id);

                foreach (var item in pending.Values.Where(i => i.SentenceId > revisedSentenceId && i.SubmittedRevision > 0))
                {
                    item.ContextInvalidated = true;
                    item.FirstUnsentChangeAt ??= now;
                }

                foreach (var t in tracked.Values.Where(i => i.SentenceId > revisedSentenceId).OrderBy(i => i.SentenceId).Take(Math.Max(1, maxContexts)))
                {
                    if (pending.TryGetValue(t.SentenceId, out var existing))
                    {
                        existing.ContextInvalidated = true;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                    else
                    {
                        pending[t.SentenceId] = new PendingCaption(t.SentenceId, t.Revision, t.Text, t.IsFinal, now) { ContextInvalidated = true };
                    }
                }
            }
            return cancellations;
        }

        private void DispatchLocked(
            PendingCaption c, DateTimeOffset now,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider,
            List<TranslationRequest> toStart, List<ReusedTranslation> reused)
        {
            var contexts = contextProvider(sessionId, c.SentenceId);
            var settings = settingsProvider();
            var request = new TranslationRequest(sessionId, c.SentenceId, c.Revision, c.Text, c.IsFinal, contexts, settings);

            CompletedTranslation? prior = null;
            bool canReuse = c.IsFinal && !c.ContextInvalidated &&
                completedTranslations.TryGetValue(c.SentenceId, out prior) &&
                prior.ConfigurationVersion == settings.ConfigurationVersion &&
                string.Equals(prior.NormalizedSource, NormalizeNeutral(c.Text), StringComparison.Ordinal) &&
                string.Equals(prior.ContextSignature, BuildContextSignature(contexts), StringComparison.Ordinal);

            c.LastSubmittedAt = now;
            c.SubmittedRevision = c.Revision;
            c.SubmittedAsFinal = c.IsFinal;
            c.ContextInvalidated = false;
            c.FirstUnsentChangeAt = null;

            if (canReuse)
            {
                reused.Add(new(request, prior!.TranslatedText, prior.ElapsedMilliseconds));
                return;
            }
            activeRequests[c.SentenceId] = new(request, now);
            toStart.Add(request);
        }

        private static bool ShouldPreempt(ActiveRequest active, PendingCaption c, DateTimeOffset now)
        {
            if (c.ContextInvalidated)
                return true;
            if (c.IsFinal)
                return !string.Equals(NormalizeNeutral(c.Text), NormalizeNeutral(active.Request.Text), StringComparison.Ordinal)
                    && c.Revision > active.Request.Revision;
            return c.Revision > active.Request.Revision && now - active.StartedAt >= DraftStallPreemptTimeout;
        }

        private static bool NeedsSubmission(PendingCaption item) =>
            item.ContextInvalidated || item.SubmittedRevision < item.Revision || (item.IsFinal && !item.SubmittedAsFinal);

        private static bool IsReady(PendingCaption item, DateTimeOffset now, TimeSpan throttle)
        {
            if (!NeedsSubmission(item))
                return false;
            if (item.IsFinal || item.ContextInvalidated)
                return true;
            if (item.LastSubmittedAt == null)
                return HasEnoughInitialContent(item.Text) || (item.FirstUnsentChangeAt.HasValue && now - item.FirstUnsentChangeAt.Value >= InitialDraftDelay);

            var sinceLast = now - item.LastSubmittedAt.Value;
            return sinceLast >= throttle ||
                (EndsWithClause(item.Text) && sinceLast >= ClauseTriggerMinInterval) ||
                (item.FirstUnsentChangeAt.HasValue && now - item.FirstUnsentChangeAt.Value >= TranslationMaxWait);
        }

        private static bool HasEnoughInitialContent(string text)
        {
            int words = 0, cjk = 0;
            bool inWord = false;
            foreach (char ch in text)
            {
                if (Array.IndexOf(ClausePunctuation, ch) >= 0)
                    return true;
                if (TextUtil.isCJChar(ch) && ++cjk >= 4)
                    return true;
                if (char.IsWhiteSpace(ch))
                    inWord = false;
                else if (!inWord && (inWord = true) && ++words >= 2)
                    return true;
            }
            return false;
        }

        private static bool EndsWithClause(string text)
        {
            string trimmed = text.TrimEnd();
            return trimmed.Length > 0 && Array.IndexOf(ClausePunctuation, trimmed[^1]) >= 0;
        }

        private static string NormalizeNeutral(string text) => text.Trim().TrimEnd(NeutralTrailingPunctuation).Trim();

        private static string BuildContextSignature(IReadOnlyList<TranslationContext> contexts)
        {
            if (contexts.Count == 0)
                return "";
            var sb = new StringBuilder();
            foreach (var c in contexts)
                sb.Append(c.SourceText.Length).Append(':').Append(c.SourceText).Append('|')
                  .Append(c.TranslatedText.Length).Append(':').Append(c.TranslatedText).Append('|');
            return sb.ToString();
        }

        private sealed record TrackedSentence(long SentenceId, int Revision, string Text, bool IsFinal);
        private sealed record ActiveRequest(TranslationRequest Request, DateTimeOffset StartedAt);
        private sealed record CompletedTranslation(string NormalizedSource, string TranslatedText, long ConfigurationVersion, string ContextSignature, long ElapsedMilliseconds);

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
}
