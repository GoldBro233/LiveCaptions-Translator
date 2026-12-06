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
            Channel.CreateUnbounded<TranslationTaskUpdate>(new() { SingleReader = true, SingleWriter = false });
        private static readonly TimeSpan UiFlushInterval = TimeSpan.FromMilliseconds(45);

        private static bool logOnlyFlag;
        private static readonly bool initialized;
        private static long uiDisplayGeneration;
        private static PendingDisplayUpdate? pendingUiDisplay;
        private static DateTimeOffset lastUiFlushUtc = DateTimeOffset.MinValue;
        private static bool uiFlushScheduled;
        private static long? lastRenderedSentenceId;
        private static int lastRenderedRevision;
        private static string lastRenderedText = "";
        private static long lastRenderedLatencyMs;

        public static AutomationElement? Window { get; set; }
        public static Caption Caption { get; }
        public static Setting Setting { get; }
        public static bool FirstUseFlag { get; set; }
        public static event Action? TranslationLogged;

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

        static Translator()
        {
            Window = LaunchHiddenLiveCaptions();
            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), Setting.FILENAME)))
                FirstUseFlag = true;

            Caption = Caption.GetInstance();
            Setting = Setting.Load();
            Setting.ActiveChangeHandler = affectsTranslation =>
            {
                Setting.Save();
                if (affectsTranslation)
                    ConfigurationChanged();
            };
            translationTaskQueue.Updated += update => updateChannel.Writer.TryWrite(update);
            _ = Task.Run(ProcessUpdatesLoopAsync);
            initialized = true;
        }

        private static AutomationElement LaunchHiddenLiveCaptions()
        {
            var win = LiveCaptionsHandler.LaunchLiveCaptions();
            LiveCaptionsHandler.FixLiveCaptions(win);
            LiveCaptionsHandler.HideLiveCaptions(win);
            return win;
        }

        public static void SyncLoop()
        {
            while (!lifetime.IsCancellationRequested)
            {
                if (Window == null)
                {
                    Window = LaunchHiddenLiveCaptions();
                    BeginNewSession(clearContexts: true, resetTracker: true);
                    lifetime.Token.WaitHandle.WaitOne(2000);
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
                    lifetime.Token.WaitHandle.WaitOne(25);
                    continue;
                }

                fullText = NormalizeCaption(fullText);
                var snapshot = sentenceTracker.Update(fullText);
                if (snapshot.SourceReset)
                {
                    BeginNewSession(clearContexts: true, resetTracker: true);
                    snapshot = sentenceTracker.Update(fullText);
                }

                if (snapshot.Sentences.Count > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    var latest = snapshot.Sentences[^1];
                    bool sentenceChanged = scheduler.SetCurrentSentence(latest.Id);
                    if (sentenceChanged)
                        InvalidatePendingUiDisplay(resetRenderedState: true);
                    UpdateOriginalDisplay(snapshot, latest, sentenceChanged);

                    foreach (var s in snapshot.Sentences.Where(s => s.Changed))
                        scheduler.ScheduleSentence(s, now);

                    scheduler.PromotePausedSentence(now);
                    TrySubmitNext();
                }

                lifetime.Token.WaitHandle.WaitOne(25);
            }
        }

        public static void ConfigurationChanged()
        {
            if (initialized)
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

        private static void TrySubmitNext()
        {
            var throttle = TimeSpan.FromMilliseconds(Math.Clamp(Setting.MaxSyncInterval * 100, 100, 1000));
            var work = scheduler.DequeueNextWork(
                DateTimeOffset.UtcNow,
                throttle,
                Setting.ContextAware,
                (sessionId, sentenceId) => Setting.ContextAware
                    ? Caption.GetAwareContextSnapshot(Setting.NumContexts, sessionId, sentenceId)
                    : [],
                Setting.CreateTranslationSnapshot);

            foreach (var (sessionId, sentenceId) in work.Cancellations)
                translationTaskQueue.CancelSentence(sessionId, sentenceId);

            foreach (var reused in work.ReusedCompletions)
            {
                if (LogOnlyFlag)
                    _ = CommitAsync(reused.Request, "N/A", isLogOnly: true);
                else
                    updateChannel.Writer.TryWrite(new(reused.Request, TranslationUpdateKind.Completed, reused.TranslatedText, null, reused.ElapsedMilliseconds));
            }

            foreach (var request in work.RequestsToStart)
            {
                if (LogOnlyFlag)
                    _ = CommitAsync(request, "N/A", isLogOnly: true);
                else
                    translationTaskQueue.Enqueue(request);
            }
        }

        private static async Task ProcessUpdatesLoopAsync()
        {
            try
            {
                await foreach (var update in updateChannel.Reader.ReadAllAsync(lifetime.Token))
                {
                    try { await HandleTranslationUpdateAsync(update); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        await RunOnUiAsync(() => SnackbarHost.Show(
                            "[ERROR] Translation update failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true));
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        private static async Task HandleTranslationUpdateAsync(TranslationTaskUpdate update)
        {
            if (!scheduler.IsActiveSession(update.Request))
                return;

            if (update.Kind == TranslationUpdateKind.Text)
            {
                if (scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                    ScheduleDisplayUpdate(new(update.Request, update.Text, IsProvisional: true, IsStreamingDelta: true, IsError: false, update.ElapsedMilliseconds));
                return;
            }

            if (update.Kind == TranslationUpdateKind.Completed)
            {
                scheduler.RecordCompletedTranslation(update.Request, update.Text, update.ElapsedMilliseconds);
                if (scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                {
                    bool provisional = !update.Request.IsFinal || !scheduler.IsLatestRevision(update.Request);
                    await FlushDisplayImmediatelyAsync(new(update.Request, update.Text, provisional, IsStreamingDelta: false, IsError: false, update.ElapsedMilliseconds));
                }

                bool wasContextRevision = scheduler.CanCommitFinal(update.Request) && !LogOnlyFlag &&
                    !string.IsNullOrWhiteSpace(update.Text) && await CommitAsync(update.Request, update.Text, isLogOnly: false);

                scheduler.FinishRequest(update.Request);
                if (wasContextRevision && Setting.ContextAware)
                {
                    foreach (var (sid, sentId) in scheduler.InvalidateDependentSentences(update.Request.SessionId, update.Request.SentenceId, Setting.NumContexts, DateTimeOffset.UtcNow))
                        translationTaskQueue.CancelSentence(sid, sentId);
                }
                TrySubmitNext();
                return;
            }

            if (update.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
            {
                if (scheduler.IsLatestRevision(update.Request) && scheduler.CanDisplayUpdate(update.Request, markAsDisplayed: false))
                {
                    string prefix = update.Kind == TranslationUpdateKind.Failed ? "[ERROR]" : "[WARNING]";
                    string msg = StripPrefix(update.Error ?? "Translation did not complete.", prefix);
                    await FlushDisplayImmediatelyAsync(new(update.Request, $"{prefix} {msg}", IsProvisional: false, IsStreamingDelta: false, IsError: true, update.ElapsedMilliseconds));
                }
                scheduler.FinishRequest(update.Request);
                TrySubmitNext();
            }
        }

        private static async Task<bool> CommitAsync(TranslationRequest request, string translatedText, bool isLogOnly)
        {
            bool entered = false;
            try
            {
                await historyLock.WaitAsync(lifetime.Token);
                entered = true;
                if (!scheduler.CanCommitFinal(request))
                    return false;

                var entry = await SQLiteHistoryLogger.UpsertTranslation(request, translatedText, lifetime.Token);
                bool wasPreviouslyCommitted = !isLogOnly && scheduler.MarkCommitted(request);

                await RunOnUiAsync(() =>
                {
                    if (!scheduler.CanCommitFinal(request))
                        return;
                    Caption.UpsertContext(entry);
                    TranslationLogged?.Invoke();
                });
                return wasPreviouslyCommitted;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) when (!isLogOnly)
            {
                await RunOnUiAsync(() => SnackbarHost.Show(
                    "[ERROR] Logging history failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true));
                return false;
            }
            finally
            {
                if (entered)
                    historyLock.Release();
                if (isLogOnly)
                {
                    scheduler.FinishRequest(request);
                    TrySubmitNext();
                }
            }
        }

        private static void UpdateOriginalDisplay(CaptionSnapshot snapshot, CaptionSentence latest, bool sentenceChanged)
        {
            Guid sessionId = scheduler.SessionId;
            string overlay = string.Join(" ", snapshot.Sentences.TakeLast(Math.Max(1, Setting.DisplaySentences + 1)).Select(s => s.Text));
            DispatchUi(() =>
            {
                Caption.SetCurrentDisplaySentence(sessionId, latest.Id);
                Caption.OverlayOriginalCaption = overlay;
                Caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(latest.Text, TextUtil.VERYLONG_THRESHOLD);
                Caption.OriginalCaption = latest.Text;
                if (sentenceChanged)
                {
                    Caption.IsTranslationProvisional = false;
                    Caption.TranslatedCaption = Caption.DisplayTranslatedCaption =
                        Caption.OverlayCurrentTranslation = Caption.OverlayNoticePrefix = "";
                }
                if (LogOnlyFlag)
                {
                    Caption.IsTranslationProvisional = false;
                    Caption.DisplayTranslatedCaption = Caption.OverlayNoticePrefix = "[Paused]";
                }
            });
        }

        private static void ScheduleDisplayUpdate(PendingDisplayUpdate display)
        {
            long generation;
            TimeSpan delay = TimeSpan.Zero;
            bool flushNow = false;
            bool startTimer = false;

            lock (uiDisplayLock)
            {
                generation = uiDisplayGeneration;
                pendingUiDisplay = display;
                if (!uiFlushScheduled)
                {
                    var elapsed = DateTimeOffset.UtcNow - lastUiFlushUtc;
                    if (elapsed >= UiFlushInterval)
                        flushNow = true;
                    else
                    {
                        uiFlushScheduled = startTimer = true;
                        delay = TimeSpan.FromMilliseconds(Math.Max(1, (UiFlushInterval - elapsed).TotalMilliseconds));
                    }
                }
            }

            if (flushNow)
                _ = FlushPendingDisplayAsync(generation);
            else if (startTimer)
                _ = FlushAfterDelayAsync(generation, delay);
        }

        private static async Task FlushAfterDelayAsync(long generation, TimeSpan delay)
        {
            try { await Task.Delay(delay, lifetime.Token); }
            catch (OperationCanceledException)
            {
                lock (uiDisplayLock) uiFlushScheduled = false;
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

        private static async Task FlushDisplayImmediatelyAsync(PendingDisplayUpdate display)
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
                    lastRenderedText = "";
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
                    if (display.IsStreamingDelta && !display.IsError &&
                        lastRenderedSentenceId == display.Request.SentenceId &&
                        display.Request.Revision > lastRenderedRevision &&
                        lastRenderedText.Length > 0 &&
                        display.Text.Length < Math.Max(1, lastRenderedText.Length - 2))
                        return;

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
                string shortened = TextUtil.ShortenDisplaySentence(display.Text, TextUtil.VERYLONG_THRESHOLD);
                string noticePrefix = display.IsError ? "" : FormatNoticePrefix(Setting.MainWindow.LatencyShow, effectiveLatencyMs);

                Caption.TranslatedCaption = display.Text;
                Caption.DisplayTranslatedCaption = noticePrefix.Length > 0 ? $"{noticePrefix} {shortened}" : shortened;
                Caption.OverlayNoticePrefix = noticePrefix;
                Caption.OverlayCurrentTranslation = display.Text;
            });
        }

        internal static string FormatNoticePrefix(bool latencyShow, long latencyMilliseconds) =>
            latencyShow ? $"[{Math.Max(0, latencyMilliseconds)}ms]" : "";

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
            DispatchUi(() =>
            {
                if (clearContexts)
                    Caption.ClearContexts();
                Caption.SetCurrentDisplaySentence(null, null);
                Caption.IsTranslationProvisional = false;
                Caption.OriginalCaption = Caption.TranslatedCaption = Caption.DisplayOriginalCaption =
                    Caption.DisplayTranslatedCaption = Caption.OverlayCurrentTranslation = Caption.OverlayNoticePrefix = "";
                Caption.OverlayOriginalCaption = " ";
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

        private static void DispatchUi(Action action)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess())
                action();
            else
                d.BeginInvoke(action);
        }

        private static Task RunOnUiAsync(Action action)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return d.InvokeAsync(action).Task;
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
