using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator;

public static class Translator
{
    private static readonly object uiDisplayLock = new();
    private static readonly CaptionSentenceTracker sentenceTracker = new();
    private static readonly TranslationScheduler scheduler = new();
    private static readonly TranslationTaskQueue taskQueue = new();
    private static readonly SemaphoreSlim historyLock = new(1, 1);
    private static readonly CancellationTokenSource lifetime = new();
    private static readonly Channel<TranslationTaskUpdate> updateChannel =
        Channel.CreateUnbounded<TranslationTaskUpdate>(new() { SingleReader = true, SingleWriter = false });
    private static readonly TimeSpan UiFlushInterval = TimeSpan.FromMilliseconds(45);

    private static bool logOnlyFlag;
    private static readonly bool initialized;
    private static long uiGen, lastLatencyMs;
    private static PendingDisplay? pendingDisplay;
    private static DateTimeOffset lastFlushUtc = DateTimeOffset.MinValue;
    private static bool flushScheduled;
    private static long? lastSentenceId;
    private static int lastRevision;
    private static string lastText = "";
    private static string lastRawCaption = "";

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
            if (logOnlyFlag == value) return;
            logOnlyFlag = value;
            BeginNewSession(clearContexts: true);
        }
    }

    static Translator()
    {
        try { Window = LaunchHiddenLiveCaptions(); }
        catch { Window = null; }
        if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), Setting.FILENAME)))
            FirstUseFlag = true;
        Caption = Caption.GetInstance();
        Setting = Setting.Load();
        Setting.ActiveChangeHandler = affects => { Setting.ScheduleSave(); if (affects) ConfigurationChanged(); };
        taskQueue.Updated += u => updateChannel.Writer.TryWrite(u);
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
                try
                {
                    Window = LaunchHiddenLiveCaptions();
                    BeginNewSession(clearContexts: true);
                }
                catch (Exception ex)
                {
                    Window = null;
                    _ = RunOnUiAsync(() => SnackbarHost.Show(
                        "[ERROR] Failed to launch LiveCaptions.", ex.Message, SnackbarType.Error, timeout: 3, closeButton: true));
                }
                lifetime.Token.WaitHandle.WaitOne(2000);
                continue;
            }

            string fullText;
            try
            {
                _ = Window.Current.Name;
                fullText = LiveCaptionsHandler.GetCaptions(Window);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                Window = null;
                BeginNewSession(clearContexts: true);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(fullText))
            {
                if (string.Equals(fullText, lastRawCaption, StringComparison.Ordinal))
                {
                    if (scheduler.HasPendingWork)
                    {
                        scheduler.PromotePausedSentence(DateTimeOffset.UtcNow);
                        TrySubmitNext();
                    }
                }
                else
                {
                    string rawText = fullText;
                    lastRawCaption = rawText;
                    fullText = TextUtil.NormalizeCaption(fullText);
                    var snapshot = sentenceTracker.Update(fullText);
                    if (snapshot.SourceReset)
                    {
                        BeginNewSession(clearContexts: true);
                        lastRawCaption = rawText;
                        snapshot = sentenceTracker.Update(fullText);
                    }
                    if (snapshot.Sentences.Count > 0)
                    {
                        var now = DateTimeOffset.UtcNow;
                        var latest = snapshot.Sentences[^1];
                        bool changed = scheduler.SetCurrentSentence(latest.Id);
                        if (changed) ResetDisplayThrottle(resetRendered: true);
                        UpdateOriginalDisplay(snapshot, latest, changed);
                        foreach (var s in snapshot.Sentences)
                            if (s.Changed) scheduler.ScheduleSentence(s, now);
                        scheduler.PromotePausedSentence(now);
                        TrySubmitNext();
                    }
                }
            }
            lifetime.Token.WaitHandle.WaitOne(25);
        }
    }

    public static void ConfigurationChanged() { if (initialized) BeginNewSession(clearContexts: true); }
    public static void ClearContexts() => Caption.ClearContexts();

    public static void Shutdown()
    {
        lifetime.Cancel();
        updateChannel.Writer.TryComplete();
        taskQueue.CancelAll();
        BeginNewSession(clearContexts: false);
        Setting.FlushPendingSave();
    }

    private static void TrySubmitNext()
    {
        var work = scheduler.DequeueNextWork(
            DateTimeOffset.UtcNow,
            TimeSpan.FromMilliseconds(Math.Clamp(Setting.MaxSyncInterval * 100, 100, 1000)),
            Setting.ContextAware,
            (sid, sentId) => Setting.ContextAware ? Caption.GetAwareContextSnapshot(Setting.NumContexts, sid, sentId) : [],
            Setting.CreateTranslationSnapshot);

        foreach (var (sid, sentId) in work.Cancellations)
            taskQueue.CancelSentence(sid, sentId);

        foreach (var reused in work.ReusedCompletions)
        {
            if (LogOnlyFlag) _ = CommitAsync(reused.Request, "N/A", isLogOnly: true);
            else updateChannel.Writer.TryWrite(new(reused.Request, TranslationUpdateKind.Completed, reused.TranslatedText, null, reused.ElapsedMilliseconds));
        }
        foreach (var req in work.RequestsToStart)
        {
            if (LogOnlyFlag) _ = CommitAsync(req, "N/A", isLogOnly: true);
            else taskQueue.Enqueue(req);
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
                    await RunOnUiAsync(() => SnackbarHost.Show("[ERROR] Translation update failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true));
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private static async Task HandleTranslationUpdateAsync(TranslationTaskUpdate u)
    {
        if (!scheduler.IsActiveSession(u.Request)) return;

        if (u.Kind == TranslationUpdateKind.Text)
        {
            if (scheduler.CanDisplayUpdate(u.Request, false))
                ScheduleDisplayUpdate(new(u.Request, u.Text, true, true, false, u.ElapsedMilliseconds));
            return;
        }

        if (u.Kind == TranslationUpdateKind.Completed)
        {
            scheduler.RecordCompletedTranslation(u.Request, u.Text, u.ElapsedMilliseconds);
            if (scheduler.CanDisplayUpdate(u.Request, false))
            {
                bool provisional = !u.Request.IsFinal || !scheduler.IsLatestRevision(u.Request);
                await FlushDisplayNowAsync(new(u.Request, u.Text, provisional, false, false, u.ElapsedMilliseconds));
            }
            bool contextChanged = scheduler.CanCommitFinal(u.Request) && !LogOnlyFlag &&
                !string.IsNullOrWhiteSpace(u.Text) && await CommitAsync(u.Request, u.Text, isLogOnly: false);

            scheduler.FinishRequest(u.Request);
            if (contextChanged && Setting.ContextAware)
            {
                foreach (var (sid, sentId) in scheduler.InvalidateDependentSentences(u.Request.SessionId, u.Request.SentenceId, Setting.NumContexts, DateTimeOffset.UtcNow))
                    taskQueue.CancelSentence(sid, sentId);
            }
            TrySubmitNext();
            return;
        }

        if (u.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
        {
            if (scheduler.IsLatestRevision(u.Request) && scheduler.CanDisplayUpdate(u.Request, false))
            {
                string prefix = u.Kind == TranslationUpdateKind.Failed ? "[ERROR]" : "[WARNING]";
                string msg = (u.Error ?? "Translation did not complete.").Trim();
                while (msg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) msg = msg[prefix.Length..].TrimStart();
                await FlushDisplayNowAsync(new(u.Request, $"{prefix} {(msg.Length > 0 ? msg : "Translation did not complete.")}", false, false, true, u.ElapsedMilliseconds));
            }
            scheduler.FinishRequest(u.Request);
            TrySubmitNext();
        }
    }

    private static async Task<bool> CommitAsync(TranslationRequest req, string translatedText, bool isLogOnly)
    {
        bool entered = false;
        try
        {
            await historyLock.WaitAsync(lifetime.Token);
            entered = true;
            if (!scheduler.CanCommitFinal(req)) return false;

            var entry = await SQLiteHistoryLogger.UpsertTranslation(req, translatedText, lifetime.Token);
            bool wasCommitted = !isLogOnly && scheduler.MarkCommitted(req);
            await RunOnUiAsync(() =>
            {
                if (!scheduler.CanCommitFinal(req)) return;
                Caption.UpsertContext(entry);
                TranslationLogged?.Invoke();
            });
            return wasCommitted;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (!isLogOnly)
        {
            await RunOnUiAsync(() => SnackbarHost.Show("[ERROR] Logging history failed.", ex.Message, SnackbarType.Error, timeout: 2, closeButton: true));
            return false;
        }
        finally
        {
            if (entered) historyLock.Release();
            if (isLogOnly) { scheduler.FinishRequest(req); TrySubmitNext(); }
        }
    }

    private static void UpdateOriginalDisplay(CaptionSnapshot snapshot, CaptionSentence latest, bool sentenceChanged)
    {
        Guid sid = scheduler.SessionId;
        var visible = snapshot.Sentences.TakeLast(Math.Max(1, Setting.DisplaySentences + 1)).ToArray();
        string prevOriginal = visible.Length > 1
            ? string.Join(" ", visible.Take(visible.Length - 1).Select(s => s.Text)) + " "
            : "";
        string currOriginal = latest.Text;
        string overlay = prevOriginal + currOriginal;
        _ = RunOnUiAsync(() =>
        {
            Caption.SetCurrentDisplaySentence(sid, latest.Id);
            Caption.OverlayPreviousOriginal = prevOriginal;
            Caption.OverlayCurrentOriginal = currOriginal;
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
                Caption.DisplayTranslatedCaption = "[Paused]";
                Caption.OverlayNoticePrefix = "[Paused] ";
            }
        });
    }

    private static void ScheduleDisplayUpdate(PendingDisplay display)
    {
        long gen;
        TimeSpan delay = TimeSpan.Zero;
        bool flushNow = false, startTimer = false;
        lock (uiDisplayLock)
        {
            gen = uiGen;
            pendingDisplay = display;
            if (!flushScheduled)
            {
                var elapsed = DateTimeOffset.UtcNow - lastFlushUtc;
                if (elapsed >= UiFlushInterval) flushNow = true;
                else
                {
                    flushScheduled = startTimer = true;
                    delay = TimeSpan.FromMilliseconds(Math.Max(1, (UiFlushInterval - elapsed).TotalMilliseconds));
                }
            }
        }
        if (flushNow) _ = FlushPendingAsync(gen, TimeSpan.Zero);
        else if (startTimer) _ = FlushPendingAsync(gen, delay);
    }

    private static async Task FlushPendingAsync(long gen, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
        {
            try { await Task.Delay(delay, lifetime.Token); }
            catch (OperationCanceledException) { lock (uiDisplayLock) flushScheduled = false; return; }
        }
        PendingDisplay? toRender;
        lock (uiDisplayLock)
        {
            flushScheduled = false;
            if (gen != uiGen || pendingDisplay == null) return;
            toRender = pendingDisplay;
            pendingDisplay = null;
            lastFlushUtc = DateTimeOffset.UtcNow;
        }
        await ApplyDisplayAsync(toRender);
    }

    private static Task FlushDisplayNowAsync(PendingDisplay display)
    {
        lock (uiDisplayLock)
        {
            uiGen++;
            pendingDisplay = null;
            flushScheduled = false;
            lastFlushUtc = DateTimeOffset.UtcNow;
        }
        return ApplyDisplayAsync(display);
    }

    private static void ResetDisplayThrottle(bool resetRendered = false)
    {
        lock (uiDisplayLock)
        {
            uiGen++;
            pendingDisplay = null;
            flushScheduled = false;
            if (resetRendered) { lastSentenceId = null; lastRevision = 0; lastText = ""; lastLatencyMs = 0; }
        }
    }

    private static async Task ApplyDisplayAsync(PendingDisplay d)
    {
        if (string.IsNullOrWhiteSpace(d.Text)) return;
        await RunOnUiAsync(() =>
        {
            if (!scheduler.CanDisplayUpdate(d.Request, false)) return;
            long latencyMs;
            lock (uiDisplayLock)
            {
                if (d.IsStreamingDelta && !d.IsError && lastSentenceId == d.Request.SentenceId &&
                    d.Request.Revision > lastRevision && lastText.Length > 0 &&
                    d.Text.Length < Math.Max(1, lastText.Length - 2))
                    return;

                latencyMs = d.ElapsedMs > 0 ? d.ElapsedMs : (lastSentenceId == d.Request.SentenceId ? lastLatencyMs : 0);
                lastSentenceId = d.Request.SentenceId;
                lastRevision = d.Request.Revision;
                lastText = d.Text;
                if (latencyMs > 0) lastLatencyMs = latencyMs;
            }
            if (!scheduler.CanDisplayUpdate(d.Request, true)) return;

            Caption.IsTranslationProvisional = d.IsProvisional;
            string shortened = TextUtil.ShortenDisplaySentence(d.Text, TextUtil.VERYLONG_THRESHOLD);
            string notice = d.IsError ? "" : FormatNoticePrefix(Setting.MainWindow.LatencyShow, latencyMs);
            Caption.TranslatedCaption = d.Text;
            Caption.DisplayTranslatedCaption = notice.Length > 0 ? $"{notice} {shortened}" : shortened;
            Caption.OverlayNoticePrefix = notice.Length > 0 ? notice + " " : "";
            Caption.OverlayCurrentTranslation = d.Text;
        });
    }

    internal static string FormatNoticePrefix(bool latencyShow, long latencyMilliseconds) =>
        latencyShow ? $"[{Math.Max(0, latencyMilliseconds)}ms]" : "";

    private static void BeginNewSession(bool clearContexts)
    {
        lastRawCaption = "";
        ResetDisplayThrottle(resetRendered: true);
        scheduler.ResetSession();
        sentenceTracker.Reset();
        taskQueue.CancelAll();
        _ = RunOnUiAsync(() =>
        {
            if (clearContexts) Caption.ClearContexts();
            Caption.SetCurrentDisplaySentence(null, null);
            Caption.IsTranslationProvisional = false;
            Caption.OriginalCaption = Caption.TranslatedCaption = Caption.DisplayOriginalCaption =
                Caption.DisplayTranslatedCaption = Caption.OverlayCurrentTranslation = Caption.OverlayNoticePrefix =
                Caption.OverlayPreviousOriginal = "";
            Caption.OverlayCurrentOriginal = Caption.OverlayOriginalCaption = " ";
        });
    }

    private static Task RunOnUiAsync(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) { action(); return Task.CompletedTask; }
        return d.InvokeAsync(action).Task;
    }

    private sealed record PendingDisplay(TranslationRequest Request, string Text, bool IsProvisional, bool IsStreamingDelta, bool IsError, long ElapsedMs);
}
