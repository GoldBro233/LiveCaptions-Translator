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
        private static readonly object uiDisplayLock = new();
        private static readonly CaptionSentenceTracker sentenceTracker = new();
        private static readonly TranslationScheduler scheduler = new();
        private static readonly TranslationTaskQueue translationTaskQueue = new();
        private static readonly SemaphoreSlim historyLock = new(1, 1);
        private static readonly CancellationTokenSource lifetime = new();
        private static readonly Channel<TranslationTaskUpdate> updateChannel =
            Channel.CreateUnbounded<TranslationTaskUpdate>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        private static AutomationElement? window;
        private static Caption? caption;
        private static Setting? setting;
        private static bool logOnlyFlag;
        private static bool initialized;

        private static long uiDisplayGeneration;
        private static PendingDisplayUpdate? pendingUiDisplay;
        private static DateTimeOffset lastUiFlushUtc = DateTimeOffset.MinValue;
        private static bool uiFlushScheduled;
        private static long? lastRenderedSentenceId;
        private static int lastRenderedRevision;
        private static string lastRenderedText = string.Empty;
        private static long lastRenderedLatencyMs;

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
                bool sentenceChanged = scheduler.SetCurrentSentence(latest.Id);
                if (sentenceChanged)
                    InvalidatePendingUiDisplay(resetRenderedState: true);
                UpdateOriginalDisplay(snapshot, latest, sentenceChanged);

                foreach (var sentence in snapshot.Sentences)
                {
                    if (!sentence.Changed)
                        continue;
                    scheduler.ScheduleSentence(sentence, now);
                }

                scheduler.PromotePausedSentence(now);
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

        private static void TrySubmitNext()
        {
            var work = scheduler.DequeueNextWork(
                DateTimeOffset.UtcNow,
                GetTranslationThrottle(),
                Setting.ContextAware,
                (activeSessionId, sentenceId) => Setting.ContextAware
                    ? Caption.GetAwareContextSnapshot(Setting.NumContexts, activeSessionId, sentenceId)
                    : Array.Empty<TranslationContext>(),
                () => Setting.CreateTranslationSnapshot());

            foreach (var cancellation in work.Cancellations)
                translationTaskQueue.CancelSentence(cancellation.SessionId, cancellation.SentenceId);

            foreach (var reused in work.ReusedCompletions)
            {
                if (LogOnlyFlag)
                {
                    _ = CommitLogOnlyAsync(reused.Request);
                }
                else
                {
                    updateChannel.Writer.TryWrite(new TranslationTaskUpdate(
                        reused.Request,
                        TranslationUpdateKind.Completed,
                        reused.TranslatedText,
                        null,
                        reused.ElapsedMilliseconds));
                }
            }

            foreach (var request in work.RequestsToStart)
            {
                if (LogOnlyFlag)
                    _ = CommitLogOnlyAsync(request);
                else
                    translationTaskQueue.Enqueue(request);
            }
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
            if (!scheduler.IsActiveSession(update.Request))
                return;

            if (update.Kind == TranslationUpdateKind.Text)
            {
                if (scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                {
                    ScheduleDisplayUpdate(new PendingDisplayUpdate(
                        update.Request,
                        update.Text,
                        IsProvisional: true,
                        IsStreamingDelta: true,
                        IsError: false,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }
                return;
            }

            if (update.Kind == TranslationUpdateKind.Completed)
            {
                scheduler.RecordCompletedTranslation(update.Request, update.Text, update.ElapsedMilliseconds);

                if (scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                {
                    bool isStillProvisional = !update.Request.IsFinal || !scheduler.IsLatestRevision(update.Request);
                    await FlushDisplayUpdateImmediatelyAsync(new PendingDisplayUpdate(
                        update.Request,
                        update.Text,
                        IsProvisional: isStillProvisional,
                        IsStreamingDelta: false,
                        IsError: false,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }

                bool wasContextRevision = false;
                if (scheduler.CanCommitFinal(update.Request) && !LogOnlyFlag && !string.IsNullOrWhiteSpace(update.Text))
                    wasContextRevision = await CommitTranslationAsync(update.Request, update.Text);

                scheduler.FinishRequest(update.Request);
                if (wasContextRevision && Setting.ContextAware)
                {
                    var cancellations = scheduler.InvalidateDependentSentences(
                        update.Request.SessionId,
                        update.Request.SentenceId,
                        Setting.NumContexts,
                        DateTimeOffset.UtcNow);
                    foreach (var cancellation in cancellations)
                        translationTaskQueue.CancelSentence(cancellation.SessionId, cancellation.SentenceId);
                }

                TrySubmitNext();
                return;
            }

            if (update.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
            {
                // Avoid flashing transient draft errors when a newer revision is already queued to replace it.
                if (scheduler.IsLatestRevision(update.Request) &&
                    scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                {
                    string prefix = update.Kind == TranslationUpdateKind.Failed ? "[ERROR]" : "[WARNING]";
                    string message = StripPrefix(update.Error ?? "Translation did not complete.", prefix);
                    await FlushDisplayUpdateImmediatelyAsync(new PendingDisplayUpdate(
                        update.Request,
                        $"{prefix} {message}",
                        IsProvisional: false,
                        IsStreamingDelta: false,
                        IsError: true,
                        ElapsedMilliseconds: update.ElapsedMilliseconds));
                }

                scheduler.FinishRequest(update.Request);
                TrySubmitNext();
            }
        }

        private static async Task<bool> CommitTranslationAsync(TranslationRequest request, string translatedText)
        {
            bool entered = false;
            try
            {
                await historyLock.WaitAsync(lifetime.Token);
                entered = true;
                if (!scheduler.CanCommitFinal(request))
                    return false;

                var entry = await SQLiteHistoryLogger.UpsertTranslation(request, translatedText, lifetime.Token);
                bool wasPreviouslyCommitted = scheduler.MarkCommitted(request);

                await RunOnUiAsync(() =>
                {
                    if (scheduler.CanCommitFinal(request))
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

        private static async Task CommitLogOnlyAsync(TranslationRequest request)
        {
            bool entered = false;
            try
            {
                await historyLock.WaitAsync(lifetime.Token);
                entered = true;
                if (scheduler.CanCommitFinal(request))
                {
                    var entry = await SQLiteHistoryLogger.UpsertTranslation(request, "N/A", lifetime.Token);
                    await RunOnUiAsync(() =>
                    {
                        if (scheduler.CanCommitFinal(request))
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
                scheduler.FinishRequest(request);
                TrySubmitNext();
            }
        }

        private static void UpdateOriginalDisplay(CaptionSnapshot snapshot, CaptionSentence latest, bool sentenceChanged)
        {
            Guid activeSessionId = scheduler.SessionId;
            string overlay = string.Join(" ", snapshot.Sentences
                .TakeLast(Math.Max(1, Setting.DisplaySentences + 1))
                .Select(sentence => sentence.Text));
            UpdateCaption(() =>
            {
                Caption.SetCurrentDisplaySentence(activeSessionId, latest.Id);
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

        private static void InvalidatePendingUiDisplay(bool resetRenderedState = false)
        {
            lock (uiDisplayLock)
            {
                uiDisplayGeneration++;
                pendingUiDisplay = null;
                uiFlushScheduled = false;
                if (resetRenderedState)
                {
                    lastRenderedSentenceId = null;
                    lastRenderedRevision = 0;
                    lastRenderedText = string.Empty;
                    lastRenderedLatencyMs = 0;
                }
            }
        }

        private static async Task ApplyDisplayUpdateAsync(PendingDisplayUpdate display)
        {
            if (string.IsNullOrWhiteSpace(display.Text))
                return;

            await RunOnUiAsync(() =>
            {
                if (!scheduler.CanDisplayUpdate(display.Request, markAsDisplayed: false))
                    return;

                long effectiveLatencyMs;
                lock (uiDisplayLock)
                {
                    // Avoid collapsing already-displayed text back to a tiny 1-2 char streaming prefix
                    // when a newer revision of the same sentence begins streaming.
                    if (display.IsStreamingDelta &&
                        !display.IsError &&
                        lastRenderedSentenceId == display.Request.SentenceId &&
                        display.Request.Revision > lastRenderedRevision &&
                        lastRenderedText.Length > 0 &&
                        display.Text.Length < Math.Max(1, lastRenderedText.Length - 2))
                    {
                        return;
                    }

                    effectiveLatencyMs = display.ElapsedMilliseconds > 0
                        ? display.ElapsedMilliseconds
                        : (lastRenderedSentenceId == display.Request.SentenceId ? lastRenderedLatencyMs : 0);

                    lastRenderedSentenceId = display.Request.SentenceId;
                    lastRenderedRevision = display.Request.Revision;
                    lastRenderedText = display.Text;
                    if (effectiveLatencyMs > 0)
                        lastRenderedLatencyMs = effectiveLatencyMs;
                }

                if (!scheduler.CanDisplayUpdate(display.Request, markAsDisplayed: true))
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

                string noticePrefix = FormatNoticePrefix(Setting.MainWindow.LatencyShow, effectiveLatencyMs);
                string shortened = TextUtil.ShortenDisplaySentence(display.Text, TextUtil.VERYLONG_THRESHOLD);
                string displayText = noticePrefix.Length > 0
                    ? $"{noticePrefix} {shortened}"
                    : shortened;

                Caption.TranslatedCaption = display.Text;
                Caption.DisplayTranslatedCaption = displayText;
                Caption.OverlayNoticePrefix = noticePrefix;
                Caption.OverlayCurrentTranslation = display.Text;
            });
        }

        internal static string FormatNoticePrefix(bool latencyShow, long latencyMilliseconds)
        {
            if (!latencyShow)
                return string.Empty;
            long clamped = Math.Max(0, latencyMilliseconds);
            return $"[{clamped}ms]";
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
            InvalidatePendingUiDisplay(resetRenderedState: true);
            scheduler.ResetSession();
            if (resetTracker)
                sentenceTracker.Reset();
            translationTaskQueue.CancelAll();
            if (clearContexts)
                UpdateCaption(Caption.ClearContexts);
            UpdateCaption(() =>
            {
                Caption.SetCurrentDisplaySentence(null, null);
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

        private sealed record PendingDisplayUpdate(
            TranslationRequest Request,
            string Text,
            bool IsProvisional,
            bool IsStreamingDelta,
            bool IsError,
            long ElapsedMilliseconds);
    }
}
