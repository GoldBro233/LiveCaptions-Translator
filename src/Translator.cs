using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    public static class Translator
    {
        private static readonly object stateLock = new();
        private static readonly object uiDisplayLock = new();
        private static readonly CaptionSentenceTracker sentenceTracker = new();
        private static readonly TranslationTaskQueue translationTaskQueue = new();
        private static readonly SemaphoreSlim historyLock = new(1, 1);
        private static readonly CancellationTokenSource lifetime = new();
        private static readonly Channel<TranslationTaskUpdate> updateChannel =
            Channel.CreateUnbounded<TranslationTaskUpdate>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        private static readonly Dictionary<long, PendingCaption> pending = new();
        private static readonly Dictionary<long, TrackedSentenceState> trackedSentences = new();
        private static readonly Dictionary<long, int> latestRevisions = new();
        private static readonly HashSet<long> committedSentences = new();

        private static AutomationElement? window;
        private static Caption? caption;
        private static Setting? setting;
        private static Guid sessionId = Guid.NewGuid();
        private static long? currentSentenceId;
        private static TranslationRequest? activeRequest;
        private static bool logOnlyFlag;
        private static bool initialized;

        private static long uiDisplayGeneration;
        private static PendingDisplayUpdate? pendingUiDisplay;
        private static DateTimeOffset lastUiFlushUtc = DateTimeOffset.MinValue;
        private static bool uiFlushScheduled;

        private static readonly TimeSpan TranslationMaxWait = TimeSpan.FromMilliseconds(1200);
        private static readonly TimeSpan PauseFinalizeDelay = TimeSpan.FromMilliseconds(1500);
        private static readonly TimeSpan UiFlushInterval = TimeSpan.FromMilliseconds(45);

        public static AutomationElement? Window
        {
            get => window;
            set => window = value;
        }

        public static Caption Caption => caption!;
        public static Setting Setting => setting!;

        public static bool LogOnlyFlag
        {
            get => logOnlyFlag;
            set
            {
                if (logOnlyFlag == value)
                    return;
                logOnlyFlag = value;
                BeginNewSession(clearContexts: true, resetTracker: true);
            }
        }

        public static bool FirstUseFlag { get; set; }
        public static event Action? TranslationLogged;

        static Translator()
        {
            Window = LiveCaptionsHandler.LaunchLiveCaptions();
            LiveCaptionsHandler.FixLiveCaptions(Window);
            LiveCaptionsHandler.HideLiveCaptions(Window);

            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), models.Setting.FILENAME)))
                FirstUseFlag = true;

            caption = Caption.GetInstance();
            setting = Setting.Load();
            setting.ActiveChangeHandler = affectsTranslation =>
            {
                setting.Save();
                if (affectsTranslation)
                    ConfigurationChanged();
            };
            translationTaskQueue.Updated += OnTranslationUpdated;
            _ = Task.Run(ProcessUpdatesLoopAsync);
            initialized = true;
        }

        public static void SyncLoop()
        {
            while (!lifetime.IsCancellationRequested)
            {
                if (Window == null)
                {
                    Window = LiveCaptionsHandler.LaunchLiveCaptions();
                    LiveCaptionsHandler.FixLiveCaptions(Window);
                    LiveCaptionsHandler.HideLiveCaptions(Window);
                    BeginNewSession(clearContexts: true, resetTracker: true);
                    Wait(2000);
                    continue;
                }

                string fullText;
                try
                {
                    _ = Window.Current.Name;
                    fullText = LiveCaptionsHandler.GetCaptions(Window);
                }
                catch (ElementNotAvailableException)
                {
                    Window = null;
                    BeginNewSession(clearContexts: true, resetTracker: true);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(fullText))
                {
                    Wait(25);
                    continue;
                }

                fullText = NormalizeCaption(fullText);
                var snapshot = sentenceTracker.Update(fullText);
                if (snapshot.SourceReset)
                {
                    BeginNewSession(clearContexts: true, resetTracker: true);
                    snapshot = sentenceTracker.Update(fullText);
                }

                if (snapshot.Sentences.Count == 0)
                {
                    Wait(25);
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                var latest = snapshot.Sentences[^1];
                bool sentenceChanged;
                lock (stateLock)
                {
                    sentenceChanged = currentSentenceId != latest.Id;
                    currentSentenceId = latest.Id;
                }
                if (sentenceChanged)
                    InvalidatePendingUiDisplay();
                UpdateOriginalDisplay(snapshot, latest, sentenceChanged);

                foreach (var sentence in snapshot.Sentences)
                {
                    if (!sentence.Changed)
                        continue;
                    ScheduleSentence(sentence, now);
                }

                PromotePausedSentence(now);
                TrySubmitNext();
                Wait(25);
            }
        }

        public static void ConfigurationChanged()
        {
            if (!initialized)
                return;
            BeginNewSession(clearContexts: true, resetTracker: true);
        }

        public static void ClearContexts() => Caption.ClearContexts();

        public static void Shutdown()
        {
            lifetime.Cancel();
            updateChannel.Writer.TryComplete();
            translationTaskQueue.CancelAll();
            BeginNewSession(clearContexts: false, resetTracker: true);
        }

        private static TimeSpan GetTranslationThrottle()
        {
            int interval = Setting.MaxSyncInterval;
            int milliseconds = Math.Clamp(interval * 100, 100, 1000);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private static void ScheduleSentence(CaptionSentence sentence, DateTimeOffset now)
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

        private static void PromotePausedSentence(DateTimeOffset now)
        {
            lock (stateLock)
            {
                if (!currentSentenceId.HasValue ||
                    !pending.TryGetValue(currentSentenceId.Value, out var item) ||
                    item.IsFinal)
                    return;

                if (now - item.LastChangedAt < PauseFinalizeDelay)
                    return;

                item.IsFinal = true;
                item.FirstUnsentChangeAt ??= now;
                if (trackedSentences.TryGetValue(item.SentenceId, out var tracked))
                    trackedSentences[item.SentenceId] = tracked with { IsFinal = true };
            }
        }

        private static void TrySubmitNext()
        {
            TranslationRequest? request = null;
            (Guid SessionId, long SentenceId)? sentenceToCancel = null;

            lock (stateLock)
            {
                var now = DateTimeOffset.UtcNow;
                var throttle = GetTranslationThrottle();

                var readyCandidate = pending.Values
                    .Where(item => IsReadyToSubmit(item, now, throttle))
                    .OrderBy(item => item.SentenceId)
                    .FirstOrDefault();

                if (activeRequest != null)
                {
                    bool sameSentenceSuperseded =
                        pending.TryGetValue(activeRequest.SentenceId, out var currentPending) &&
                        (currentPending.Revision > activeRequest.Revision ||
                         currentPending.ContextInvalidated ||
                         (currentPending.IsFinal && !activeRequest.IsFinal));

                    bool earlierSentenceNeedsContextFirst =
                        Setting.ContextAware &&
                        readyCandidate != null &&
                        readyCandidate.SentenceId < activeRequest.SentenceId;

                    if (sameSentenceSuperseded)
                    {
                        if (readyCandidate == null || readyCandidate.SentenceId != activeRequest.SentenceId)
                            return;
                        sentenceToCancel = (activeRequest.SessionId, activeRequest.SentenceId);
                        activeRequest = null;
                    }
                    else if (earlierSentenceNeedsContextFirst)
                    {
                        sentenceToCancel = (activeRequest.SessionId, activeRequest.SentenceId);
                        if (pending.TryGetValue(activeRequest.SentenceId, out var activePending))
                            activePending.ContextInvalidated = true;
                        activeRequest = null;
                    }
                    else
                    {
                        return;
                    }
                }

                if (readyCandidate == null)
                    return;

                request = CreateRequest(readyCandidate);
                readyCandidate.LastSubmittedAt = now;
                readyCandidate.SubmittedRevision = readyCandidate.Revision;
                readyCandidate.SubmittedAsFinal = readyCandidate.IsFinal;
                readyCandidate.ContextInvalidated = false;
                readyCandidate.FirstUnsentChangeAt = null;
                activeRequest = request;
            }

            if (sentenceToCancel.HasValue)
                translationTaskQueue.CancelSentence(sentenceToCancel.Value.SessionId, sentenceToCancel.Value.SentenceId);

            if (request == null)
                return;
            if (LogOnlyFlag)
                _ = CommitLogOnlyAsync(request);
            else
                translationTaskQueue.Enqueue(request);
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
            if (item.IsFinal)
                return true;
            if (item.LastSubmittedAt == null)
                return true;
            if (now - item.LastSubmittedAt.Value >= throttle)
                return true;
            if (item.FirstUnsentChangeAt.HasValue && now - item.FirstUnsentChangeAt.Value >= TranslationMaxWait)
                return true;
            return false;
        }

        private static TranslationRequest CreateRequest(PendingCaption candidate)
        {
            var contexts = Setting.ContextAware
                ? Caption.GetAwareContextSnapshot(Setting.NumContexts, sessionId, candidate.SentenceId)
                : Array.Empty<TranslationContext>();
            return new TranslationRequest(
                sessionId,
                candidate.SentenceId,
                candidate.Revision,
                candidate.Text,
                candidate.IsFinal,
                contexts,
                Setting.CreateTranslationSnapshot());
        }

        private static void OnTranslationUpdated(TranslationTaskUpdate update)
        {
            updateChannel.Writer.TryWrite(update);
        }

        private static async Task ProcessUpdatesLoopAsync()
        {
            try
            {
                await foreach (var update in updateChannel.Reader.ReadAllAsync(lifetime.Token))
                {
                    try
                    {
                        await HandleTranslationUpdateAsync(update);
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        await RunOnUiAsync(() => SnackbarHost.Show(
                            "[ERROR] Translation update failed.", ex.Message, SnackbarType.Error,
                            timeout: 2, closeButton: true));
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }

        private static async Task HandleTranslationUpdateAsync(TranslationTaskUpdate update)
        {
            if (!IsCurrentRequest(update.Request))
                return;

            if (update.Kind == TranslationUpdateKind.Text)
            {
                if (IsCurrentDisplayedSentence(update.Request))
                {
                    ScheduleDisplayUpdate(new PendingDisplayUpdate(
                        update.Request,
                        update.Text,
                        IsProvisional: true,
                        IsError: false,
                        ErrorPrefix: string.Empty,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }
                return;
            }

            if (update.Kind == TranslationUpdateKind.Completed)
            {
                if (IsCurrentDisplayedSentence(update.Request))
                {
                    await FlushDisplayUpdateImmediatelyAsync(new PendingDisplayUpdate(
                        update.Request,
                        update.Text,
                        IsProvisional: false,
                        IsError: false,
                        ErrorPrefix: string.Empty,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }

                bool wasContextRevision = false;
                if (update.Request.IsFinal && !LogOnlyFlag && !string.IsNullOrWhiteSpace(update.Text))
                    wasContextRevision = await CommitTranslationAsync(update.Request, update.Text);

                FinishRequest(update.Request);
                if (wasContextRevision)
                    InvalidateDependentSentences(update.Request.SessionId, update.Request.SentenceId);
                return;
            }

            if (update.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
            {
                if (IsCurrentDisplayedSentence(update.Request))
                {
                    string prefix = update.Kind == TranslationUpdateKind.Failed ? "[ERROR]" : "[WARNING]";
                    string message = StripPrefix(update.Error ?? "Translation did not complete.", prefix);
                    await FlushDisplayUpdateImmediatelyAsync(new PendingDisplayUpdate(
                        update.Request,
                        $"{prefix} {message}",
                        IsProvisional: false,
                        IsError: true,
                        ErrorPrefix: prefix,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }

                FinishRequest(update.Request);
            }
        }

        private static async Task<bool> CommitTranslationAsync(TranslationRequest request, string translatedText)
        {
            bool entered = false;
            bool wasPreviouslyCommitted = false;
            try
            {
                await historyLock.WaitAsync(lifetime.Token);
                entered = true;
                if (!IsCurrentRequest(request))
                    return false;

                var entry = await SQLiteHistoryLogger.UpsertTranslation(request, translatedText, lifetime.Token);
                lock (stateLock)
                {
                    if (request.SessionId == sessionId)
                        wasPreviouslyCommitted = !committedSentences.Add(request.SentenceId);
                }

                await RunOnUiAsync(() =>
                {
                    if (IsCurrentRequest(request))
                    {
                        Caption.UpsertContext(entry);
                        TranslationLogged?.Invoke();
                    }
                });
                return wasPreviouslyCommitted;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                await RunOnUiAsync(() => SnackbarHost.Show(
                    "[ERROR] Logging history failed.", ex.Message, SnackbarType.Error,
                    timeout: 2, closeButton: true));
                return false;
            }
            finally
            {
                if (entered)
                    historyLock.Release();
            }
        }

        private static void InvalidateDependentSentences(Guid targetSessionId, long revisedSentenceId)
        {
            if (!Setting.ContextAware)
                return;

            (Guid SessionId, long SentenceId)? sentenceToCancel = null;
            bool invalidatedAny = false;
            var now = DateTimeOffset.UtcNow;

            lock (stateLock)
            {
                if (targetSessionId != sessionId)
                    return;

                if (activeRequest != null &&
                    activeRequest.SessionId == targetSessionId &&
                    activeRequest.SentenceId > revisedSentenceId)
                {
                    sentenceToCancel = (activeRequest.SessionId, activeRequest.SentenceId);
                    activeRequest = null;
                    invalidatedAny = true;
                }

                foreach (var item in pending.Values)
                {
                    if (item.SentenceId > revisedSentenceId && item.SubmittedRevision > 0)
                    {
                        item.ContextInvalidated = true;
                        item.FirstUnsentChangeAt ??= now;
                        invalidatedAny = true;
                    }
                }

                int maxAffected = Math.Max(1, Setting.NumContexts);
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
                    invalidatedAny = true;
                }
            }

            if (sentenceToCancel.HasValue)
                translationTaskQueue.CancelSentence(sentenceToCancel.Value.SessionId, sentenceToCancel.Value.SentenceId);

            if (invalidatedAny)
                TrySubmitNext();
        }

        private static async Task CommitLogOnlyAsync(TranslationRequest request)
        {
            bool entered = false;
            try
            {
                await historyLock.WaitAsync(lifetime.Token);
                entered = true;
                if (request.IsFinal && IsCurrentRequest(request))
                {
                    var entry = await SQLiteHistoryLogger.UpsertTranslation(request, "N/A", lifetime.Token);
                    await RunOnUiAsync(() =>
                    {
                        if (IsCurrentRequest(request))
                        {
                            Caption.UpsertContext(entry);
                            TranslationLogged?.Invoke();
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (entered)
                    historyLock.Release();
                FinishRequest(request);
            }
        }

        private static void FinishRequest(TranslationRequest request)
        {
            lock (stateLock)
            {
                if (activeRequest?.SessionId == request.SessionId &&
                    activeRequest.SentenceId == request.SentenceId &&
                    activeRequest.Revision == request.Revision &&
                    activeRequest.IsFinal == request.IsFinal)
                {
                    activeRequest = null;
                }

                if (request.IsFinal &&
                    pending.TryGetValue(request.SentenceId, out var item) &&
                    item.Revision == request.Revision &&
                    !item.ContextInvalidated)
                {
                    pending.Remove(request.SentenceId);
                }
            }
            TrySubmitNext();
        }

        private static bool IsCurrentRequest(TranslationRequest request)
        {
            lock (stateLock)
            {
                return request.SessionId == sessionId &&
                    latestRevisions.TryGetValue(request.SentenceId, out var revision) &&
                    revision == request.Revision;
            }
        }

        private static bool IsCurrentDisplayedSentence(TranslationRequest request)
        {
            lock (stateLock)
                return currentSentenceId == request.SentenceId;
        }

        private static void UpdateOriginalDisplay(CaptionSnapshot snapshot, CaptionSentence latest, bool sentenceChanged)
        {
            string overlay = string.Join(" ", snapshot.Sentences
                .TakeLast(Math.Max(1, Setting.DisplaySentences + 1))
                .Select(sentence => sentence.Text));
            UpdateCaption(() =>
            {
                Caption.OverlayOriginalCaption = overlay;
                Caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(
                    latest.Text, TextUtil.VERYLONG_THRESHOLD);
                Caption.OriginalCaption = latest.Text;
                if (sentenceChanged)
                {
                    Caption.IsTranslationProvisional = false;
                    Caption.TranslatedCaption = string.Empty;
                    Caption.DisplayTranslatedCaption = string.Empty;
                    Caption.OverlayCurrentTranslation = string.Empty;
                    Caption.OverlayNoticePrefix = string.Empty;
                }
                if (LogOnlyFlag)
                {
                    Caption.IsTranslationProvisional = false;
                    Caption.DisplayTranslatedCaption = "[Paused]";
                    Caption.OverlayNoticePrefix = "[Paused]";
                }
            });
        }

        private static void ScheduleDisplayUpdate(PendingDisplayUpdate display)
        {
            long generation;
            TimeSpan delay = TimeSpan.Zero;
            bool shouldStartTimer = false;
            bool flushNow = false;

            lock (uiDisplayLock)
            {
                generation = uiDisplayGeneration;
                pendingUiDisplay = display;
                var elapsed = DateTimeOffset.UtcNow - lastUiFlushUtc;
                if (!uiFlushScheduled && elapsed >= UiFlushInterval)
                {
                    flushNow = true;
                }
                else if (!uiFlushScheduled)
                {
                    uiFlushScheduled = true;
                    shouldStartTimer = true;
                    delay = UiFlushInterval - elapsed;
                    if (delay < TimeSpan.FromMilliseconds(1))
                        delay = TimeSpan.FromMilliseconds(1);
                }
                else
                {
                    delay = TimeSpan.Zero;
                }
            }

            if (flushNow)
            {
                _ = FlushPendingDisplayAsync(generation);
            }
            else if (shouldStartTimer)
            {
                _ = FlushPendingDisplayAfterDelayAsync(generation, delay);
            }
        }

        private static async Task FlushPendingDisplayAfterDelayAsync(long generation, TimeSpan delay)
        {
            try
            {
                await Task.Delay(delay, lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                lock (uiDisplayLock)
                    uiFlushScheduled = false;
                return;
            }

            await FlushPendingDisplayAsync(generation);
        }

        private static async Task FlushPendingDisplayAsync(long generation)
        {
            PendingDisplayUpdate? toRender;
            lock (uiDisplayLock)
            {
                uiFlushScheduled = false;
                if (generation != uiDisplayGeneration || pendingUiDisplay == null)
                    return;
                toRender = pendingUiDisplay;
                pendingUiDisplay = null;
                lastUiFlushUtc = DateTimeOffset.UtcNow;
            }

            await ApplyDisplayUpdateAsync(toRender);
        }

        private static async Task FlushDisplayUpdateImmediatelyAsync(PendingDisplayUpdate display)
        {
            lock (uiDisplayLock)
            {
                uiDisplayGeneration++;
                pendingUiDisplay = null;
                uiFlushScheduled = false;
                lastUiFlushUtc = DateTimeOffset.UtcNow;
            }

            await ApplyDisplayUpdateAsync(display);
        }

        private static void InvalidatePendingUiDisplay()
        {
            lock (uiDisplayLock)
            {
                uiDisplayGeneration++;
                pendingUiDisplay = null;
                uiFlushScheduled = false;
            }
        }

        private static async Task ApplyDisplayUpdateAsync(PendingDisplayUpdate display)
        {
            if (!IsCurrentRequest(display.Request) || !IsCurrentDisplayedSentence(display.Request))
                return;

            await RunOnUiAsync(() =>
            {
                if (!IsCurrentRequest(display.Request) || !IsCurrentDisplayedSentence(display.Request))
                    return;
                if (string.IsNullOrWhiteSpace(display.Text))
                    return;

                Caption.IsTranslationProvisional = display.IsProvisional;
                if (display.IsError)
                {
                    Caption.TranslatedCaption = display.Text;
                    Caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(
                        display.Text, TextUtil.VERYLONG_THRESHOLD);
                    Caption.OverlayNoticePrefix = string.Empty;
                    Caption.OverlayCurrentTranslation = display.Text;
                    return;
                }

                string noticePrefix = BuildNoticePrefix(display);
                string displayText = noticePrefix.Length > 0
                    ? $"{noticePrefix} {display.Text}"
                    : display.Text;

                Caption.TranslatedCaption = display.Text;
                Caption.DisplayTranslatedCaption = TextUtil.ShortenDisplaySentence(
                    displayText, TextUtil.VERYLONG_THRESHOLD);
                Caption.OverlayNoticePrefix = noticePrefix;
                Caption.OverlayCurrentTranslation = display.Text;
            });
        }

        private static string BuildNoticePrefix(PendingDisplayUpdate display)
        {
            string latencyPrefix = Setting.MainWindow.LatencyShow && display.ElapsedMilliseconds > 0
                ? $"[{display.ElapsedMilliseconds}ms]"
                : string.Empty;

            if (display.IsProvisional)
                return latencyPrefix.Length > 0 ? $"{latencyPrefix} [...]" : "[...]";

            return latencyPrefix;
        }

        private static string StripPrefix(string message, string prefix)
        {
            string trimmed = message.Trim();
            while (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[prefix.Length..].TrimStart();
            return trimmed.Length > 0 ? trimmed : "Translation did not complete.";
        }

        private static void BeginNewSession(bool clearContexts, bool resetTracker)
        {
            InvalidatePendingUiDisplay();
            lock (stateLock)
            {
                sessionId = Guid.NewGuid();
                currentSentenceId = null;
                activeRequest = null;
                pending.Clear();
                trackedSentences.Clear();
                latestRevisions.Clear();
                committedSentences.Clear();
                if (resetTracker)
                    sentenceTracker.Reset();
            }
            translationTaskQueue.CancelAll();
            if (clearContexts)
                UpdateCaption(Caption.ClearContexts);
            UpdateCaption(() =>
            {
                Caption.IsTranslationProvisional = false;
                Caption.OriginalCaption = string.Empty;
                Caption.TranslatedCaption = string.Empty;
                Caption.DisplayOriginalCaption = string.Empty;
                Caption.DisplayTranslatedCaption = string.Empty;
                Caption.OverlayOriginalCaption = " ";
                Caption.OverlayCurrentTranslation = string.Empty;
                Caption.OverlayNoticePrefix = string.Empty;
            });
        }

        private static string NormalizeCaption(string text)
        {
            text = RegexPatterns.Acronym().Replace(text, "$1$2");
            text = RegexPatterns.AcronymWithWords().Replace(text, "$1 $2");
            text = RegexPatterns.PunctuationSpace().Replace(text, "$1 ");
            text = RegexPatterns.CJPunctuationSpace().Replace(text, "$1");
            return TextUtil.ReplaceNewlines(text, TextUtil.MEDIUM_THRESHOLD);
        }

        private static void UpdateCaption(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                action();
            else
                dispatcher.BeginInvoke(action);
        }

        private static Task RunOnUiAsync(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return dispatcher.InvokeAsync(action).Task;
        }

        private static void Wait(int milliseconds)
        {
            lifetime.Token.WaitHandle.WaitOne(milliseconds);
        }

        private sealed record TrackedSentenceState(long SentenceId, int Revision, string Text, bool IsFinal);

        private sealed record PendingDisplayUpdate(
            TranslationRequest Request,
            string Text,
            bool IsProvisional,
            bool IsError,
            string ErrorPrefix,
            long ElapsedMilliseconds);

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
