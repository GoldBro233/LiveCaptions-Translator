using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
    internal sealed record ScheduledWork(
        IReadOnlyList<(Guid SessionId, long SentenceId)> Cancellations,
        IReadOnlyList<TranslationRequest> RequestsToStart);

    internal sealed class TranslationScheduler
    {
        public static readonly TimeSpan InitialDraftDelay = TimeSpan.FromMilliseconds(180);
        public static readonly TimeSpan ClauseTriggerMinInterval = TimeSpan.FromMilliseconds(150);
        public static readonly TimeSpan TranslationMaxWait = TimeSpan.FromMilliseconds(1200);
        public static readonly TimeSpan PauseFinalizeDelay = TimeSpan.FromMilliseconds(1500);
        public static readonly TimeSpan DraftStallPreemptTimeout = TimeSpan.FromMilliseconds(2500);
        public const int MaxConcurrentSentencesWithoutContext = 2;

        private static readonly char[] ClausePunctuation = ",，、;；—".ToCharArray();

        private readonly object stateLock = new();
        private readonly Dictionary<long, PendingCaption> pending = new();
        private readonly Dictionary<long, TrackedSentenceState> trackedSentences = new();
        private readonly Dictionary<long, int> latestRevisions = new();
        private readonly Dictionary<long, int> displayedRevisions = new();
        private readonly Dictionary<long, ActiveRequestState> activeRequests = new();
        private readonly HashSet<long> committedSentences = new();

        private Guid sessionId = Guid.NewGuid();
        private long? currentSentenceId;

        public Guid SessionId
        {
            get
            {
                lock (stateLock)
                    return sessionId;
            }
        }

        public void ResetSession()
        {
            lock (stateLock)
            {
                sessionId = Guid.NewGuid();
                currentSentenceId = null;
                pending.Clear();
                trackedSentences.Clear();
                latestRevisions.Clear();
                displayedRevisions.Clear();
                activeRequests.Clear();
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

        public void ScheduleSentence(CaptionSentence sentence, DateTimeOffset now)
        {
            lock (stateLock)
            {
                latestRevisions[sentence.Id] = sentence.Revision;
                trackedSentences[sentence.Id] = new TrackedSentenceState(
                    sentence.Id,
                    sentence.Revision,
                    sentence.Text,
                    sentence.IsFinal);

                if (pending.TryGetValue(sentence.Id, out var existing))
                {
                    bool textOrRevisionChanged = existing.Revision != sentence.Revision ||
                        !string.Equals(existing.Text, sentence.Text, StringComparison.Ordinal);
                    if (textOrRevisionChanged)
                    {
                        existing.Revision = sentence.Revision;
                        existing.Text = sentence.Text;
                        existing.LastChangedAt = now;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                    if (sentence.IsFinal && !existing.IsFinal)
                    {
                        existing.IsFinal = true;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                }
                else
                {
                    pending[sentence.Id] = new PendingCaption(
                        sentence.Id,
                        sentence.Revision,
                        sentence.Text,
                        sentence.IsFinal,
                        now);
                }
            }
        }

        public bool PromotePausedSentence(DateTimeOffset now)
        {
            lock (stateLock)
            {
                if (!currentSentenceId.HasValue ||
                    !pending.TryGetValue(currentSentenceId.Value, out var item) ||
                    item.IsFinal)
                    return false;

                if (now - item.LastChangedAt < PauseFinalizeDelay)
                    return false;

                item.IsFinal = true;
                item.FirstUnsentChangeAt ??= now;
                if (trackedSentences.TryGetValue(item.SentenceId, out var tracked))
                    trackedSentences[item.SentenceId] = tracked with { IsFinal = true };
                return true;
            }
        }

        public ScheduledWork DequeueNextWork(
            DateTimeOffset now,
            TimeSpan throttle,
            bool contextAware,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider)
        {
            var cancellations = new List<(Guid SessionId, long SentenceId)>();
            var requestsToStart = new List<TranslationRequest>();

            lock (stateLock)
            {
                var readyCandidates = pending.Values
                    .Where(item => IsReadyToSubmit(item, now, throttle))
                    .OrderBy(item => item.SentenceId)
                    .ToList();

                if (readyCandidates.Count == 0)
                    return new ScheduledWork(cancellations, requestsToStart);

                if (contextAware)
                {
                    DequeueWithContextLocked(
                        readyCandidates,
                        now,
                        contextProvider,
                        settingsProvider,
                        cancellations,
                        requestsToStart);
                }
                else
                {
                    DequeueWithoutContextLocked(
                        readyCandidates,
                        now,
                        contextProvider,
                        settingsProvider,
                        cancellations,
                        requestsToStart);
                }
            }

            return new ScheduledWork(cancellations, requestsToStart);
        }

        public bool IsActiveSession(TranslationRequest request)
        {
            lock (stateLock)
                return request.SessionId == sessionId;
        }

        public bool CanDisplayUpdate(TranslationRequest request, bool markAsDisplayed)
        {
            lock (stateLock)
            {
                if (request.SessionId != sessionId || currentSentenceId != request.SentenceId)
                    return false;

                if (displayedRevisions.TryGetValue(request.SentenceId, out var shownRevision) &&
                    request.Revision < shownRevision)
                    return false;

                if (markAsDisplayed)
                    displayedRevisions[request.SentenceId] = request.Revision;
                return true;
            }
        }

        public bool IsLatestRevision(TranslationRequest request)
        {
            lock (stateLock)
            {
                return request.SessionId == sessionId &&
                    latestRevisions.TryGetValue(request.SentenceId, out var revision) &&
                    revision == request.Revision;
            }
        }

        public bool CanCommitFinal(TranslationRequest request)
        {
            lock (stateLock)
            {
                return request.SessionId == sessionId &&
                    request.IsFinal &&
                    latestRevisions.TryGetValue(request.SentenceId, out var revision) &&
                    revision == request.Revision;
            }
        }

        public bool MarkCommitted(TranslationRequest request)
        {
            lock (stateLock)
            {
                if (request.SessionId != sessionId)
                    return false;
                return !committedSentences.Add(request.SentenceId);
            }
        }

        public void FinishRequest(TranslationRequest request)
        {
            lock (stateLock)
            {
                if (request.SessionId != sessionId)
                    return;

                if (activeRequests.TryGetValue(request.SentenceId, out var active) &&
                    active.Request.SessionId == request.SessionId &&
                    active.Request.Revision == request.Revision &&
                    active.Request.IsFinal == request.IsFinal)
                {
                    activeRequests.Remove(request.SentenceId);
                }

                if (request.IsFinal &&
                    pending.TryGetValue(request.SentenceId, out var item) &&
                    item.Revision == request.Revision &&
                    !item.ContextInvalidated)
                {
                    pending.Remove(request.SentenceId);
                }
            }
        }

        public IReadOnlyList<(Guid SessionId, long SentenceId)> InvalidateDependentSentences(
            Guid targetSessionId,
            long revisedSentenceId,
            int maxContexts,
            DateTimeOffset now)
        {
            var cancellations = new List<(Guid SessionId, long SentenceId)>();
            lock (stateLock)
            {
                if (targetSessionId != sessionId)
                    return cancellations;

                var laterActiveIds = activeRequests.Keys
                    .Where(id => id > revisedSentenceId)
                    .ToList();
                foreach (long id in laterActiveIds)
                {
                    var active = activeRequests[id];
                    activeRequests.Remove(id);
                    cancellations.Add((active.Request.SessionId, id));
                }

                foreach (var item in pending.Values)
                {
                    if (item.SentenceId > revisedSentenceId && item.SubmittedRevision > 0)
                    {
                        item.ContextInvalidated = true;
                        item.FirstUnsentChangeAt ??= now;
                    }
                }

                int maxAffected = Math.Max(1, maxContexts);
                foreach (var tracked in trackedSentences.Values
                    .Where(item => item.SentenceId > revisedSentenceId)
                    .OrderBy(item => item.SentenceId)
                    .Take(maxAffected))
                {
                    if (pending.TryGetValue(tracked.SentenceId, out var existing))
                    {
                        existing.ContextInvalidated = true;
                        existing.FirstUnsentChangeAt ??= now;
                    }
                    else
                    {
                        pending[tracked.SentenceId] = new PendingCaption(
                            tracked.SentenceId,
                            tracked.Revision,
                            tracked.Text,
                            tracked.IsFinal,
                            now)
                        {
                            ContextInvalidated = true
                        };
                    }
                }
            }

            return cancellations;
        }

        private void DequeueWithContextLocked(
            List<PendingCaption> readyCandidates,
            DateTimeOffset now,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider,
            List<(Guid SessionId, long SentenceId)> cancellations,
            List<TranslationRequest> requestsToStart)
        {
            var earliest = readyCandidates[0];
            if (activeRequests.Count > 0)
            {
                long minActiveId = activeRequests.Keys.Min();
                if (earliest.SentenceId < minActiveId)
                {
                    foreach (var active in activeRequests.Values.ToList())
                    {
                        cancellations.Add((active.Request.SessionId, active.Request.SentenceId));
                        if (pending.TryGetValue(active.Request.SentenceId, out var activePending))
                            activePending.ContextInvalidated = true;
                    }
                    activeRequests.Clear();
                }
                else if (activeRequests.TryGetValue(earliest.SentenceId, out var sameActive))
                {
                    if (!ShouldPreemptSameSentence(sameActive, earliest, now))
                        return;
                    cancellations.Add((sameActive.Request.SessionId, sameActive.Request.SentenceId));
                    activeRequests.Remove(earliest.SentenceId);
                }
                else
                {
                    return;
                }
            }

            requestsToStart.Add(StartCandidateLocked(earliest, now, contextProvider, settingsProvider));
        }

        private void DequeueWithoutContextLocked(
            List<PendingCaption> readyCandidates,
            DateTimeOffset now,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider,
            List<(Guid SessionId, long SentenceId)> cancellations,
            List<TranslationRequest> requestsToStart)
        {
            // First handle any eligible same-sentence preemptions (e.g. finalized with new text or stalled draft).
            foreach (var candidate in readyCandidates)
            {
                if (!activeRequests.TryGetValue(candidate.SentenceId, out var active))
                    continue;
                if (!ShouldPreemptSameSentence(active, candidate, now))
                    continue;

                cancellations.Add((active.Request.SessionId, active.Request.SentenceId));
                activeRequests.Remove(candidate.SentenceId);
                requestsToStart.Add(StartCandidateLocked(candidate, now, contextProvider, settingsProvider));
            }

            // Then fill remaining concurrency slots, prioritizing the live sentence so background finalization never stalls display.
            while (activeRequests.Count < MaxConcurrentSentencesWithoutContext)
            {
                PendingCaption? next = null;
                if (currentSentenceId.HasValue)
                {
                    next = readyCandidates.FirstOrDefault(item =>
                        item.SentenceId == currentSentenceId.Value &&
                        !activeRequests.ContainsKey(item.SentenceId));
                }

                next ??= readyCandidates.FirstOrDefault(item => !activeRequests.ContainsKey(item.SentenceId));
                if (next == null)
                    break;

                requestsToStart.Add(StartCandidateLocked(next, now, contextProvider, settingsProvider));
            }
        }

        private TranslationRequest StartCandidateLocked(
            PendingCaption candidate,
            DateTimeOffset now,
            Func<Guid, long, IReadOnlyList<TranslationContext>> contextProvider,
            Func<TranslationSettingsSnapshot> settingsProvider)
        {
            var contexts = contextProvider(sessionId, candidate.SentenceId);
            var request = new TranslationRequest(
                sessionId,
                candidate.SentenceId,
                candidate.Revision,
                candidate.Text,
                candidate.IsFinal,
                contexts,
                settingsProvider());

            candidate.LastSubmittedAt = now;
            candidate.SubmittedRevision = candidate.Revision;
            candidate.SubmittedAsFinal = candidate.IsFinal;
            candidate.ContextInvalidated = false;
            candidate.FirstUnsentChangeAt = null;
            activeRequests[candidate.SentenceId] = new ActiveRequestState(request, now);
            return request;
        }

        private static bool ShouldPreemptSameSentence(
            ActiveRequestState active,
            PendingCaption candidate,
            DateTimeOffset now)
        {
            if (candidate.ContextInvalidated)
                return true;

            if (candidate.IsFinal)
            {
                // If finalized with newer text, cancel obsolete draft or earlier final immediately.
                // If pause-finalized with the exact same text already in flight, let the in-flight request finish and populate cache.
                return candidate.Revision > active.Request.Revision;
            }

            // Never cancel an in-flight non-final draft for ordinary speech growth unless it has stalled.
            return candidate.Revision > active.Request.Revision &&
                now - active.StartedAt >= DraftStallPreemptTimeout;
        }

        private static bool NeedsSubmission(PendingCaption item)
        {
            return item.ContextInvalidated ||
                item.SubmittedRevision < item.Revision ||
                (item.IsFinal && !item.SubmittedAsFinal);
        }

        private static bool IsReadyToSubmit(PendingCaption item, DateTimeOffset now, TimeSpan throttle)
        {
            if (!NeedsSubmission(item))
                return false;
            if (item.IsFinal || item.ContextInvalidated)
                return true;

            if (item.LastSubmittedAt == null)
            {
                return HasEnoughInitialContent(item.Text) ||
                    (item.FirstUnsentChangeAt.HasValue && now - item.FirstUnsentChangeAt.Value >= InitialDraftDelay);
            }

            var sinceLastSubmit = now - item.LastSubmittedAt.Value;
            if (sinceLastSubmit >= throttle)
                return true;
            if (EndsWithClausePunctuation(item.Text) && sinceLastSubmit >= ClauseTriggerMinInterval)
                return true;
            if (item.FirstUnsentChangeAt.HasValue && now - item.FirstUnsentChangeAt.Value >= TranslationMaxWait)
                return true;
            return false;
        }

        private static bool HasEnoughInitialContent(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            int words = 0;
            bool inWord = false;
            int cjkCount = 0;
            foreach (char ch in text)
            {
                if (Array.IndexOf(ClausePunctuation, ch) >= 0)
                    return true;
                if (TextUtil.isCJChar(ch))
                {
                    cjkCount++;
                    if (cjkCount >= 4)
                        return true;
                }
                if (char.IsWhiteSpace(ch))
                {
                    inWord = false;
                }
                else if (!inWord)
                {
                    inWord = true;
                    words++;
                    if (words >= 2)
                        return true;
                }
            }

            return false;
        }

        private static bool EndsWithClausePunctuation(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string trimmed = text.TrimEnd();
            return trimmed.Length > 0 && Array.IndexOf(ClausePunctuation, trimmed[^1]) >= 0;
        }

        private sealed record TrackedSentenceState(long SentenceId, int Revision, string Text, bool IsFinal);
        private sealed record ActiveRequestState(TranslationRequest Request, DateTimeOffset StartedAt);

        private sealed class PendingCaption
        {
            public long SentenceId { get; }
            public int Revision { get; set; }
            public string Text { get; set; }
            public bool IsFinal { get; set; }
            public DateTimeOffset LastChangedAt { get; set; }
            public DateTimeOffset? FirstUnsentChangeAt { get; set; }
            public DateTimeOffset? LastSubmittedAt { get; set; }
            public int SubmittedRevision { get; set; }
            public bool SubmittedAsFinal { get; set; }
            public bool ContextInvalidated { get; set; }

            public PendingCaption(
                long sentenceId,
                int revision,
                string text,
                bool isFinal,
                DateTimeOffset now)
            {
                SentenceId = sentenceId;
                Revision = revision;
                Text = text;
                IsFinal = isFinal;
                LastChangedAt = now;
                FirstUnsentChangeAt = now;
            }
        }
    }
}
