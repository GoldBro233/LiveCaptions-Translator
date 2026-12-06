using System.Diagnostics;
using System.Text;

using LiveCaptionsTranslator.apis;

namespace LiveCaptionsTranslator.models;

public sealed record TranslationTaskUpdate(
    TranslationRequest Request,
    TranslationUpdateKind Kind,
    string Text,
    string? Error = null,
    long ElapsedMilliseconds = 0);

public sealed class TranslationTaskQueue
{
    private readonly object sync = new();
    private readonly Dictionary<(Guid, long), Work> latest = new();
    private readonly Dictionary<string, Shared> inFlight = new(StringComparer.Ordinal);
    private readonly TranslationCache cache;
    private readonly SemaphoreSlim activeRequests;
    private readonly Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>> translateFunc;

    public event Action<TranslationTaskUpdate>? Updated;

    public TranslationTaskQueue(
        Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>>? translateFunc = null,
        TranslationCache? cache = null,
        int maxConcurrency = 2)
    {
        this.translateFunc = translateFunc ?? TranslateAPI.TranslateAsync;
        this.cache = cache ?? new TranslationCache();
        int cap = Math.Max(1, maxConcurrency);
        activeRequests = new SemaphoreSlim(cap, cap);
    }

    public void Enqueue(TranslationRequest req)
    {
        Work work;
        Shared? toStart = null;
        string? cached = null, streamText = null;
        long streamMs = 0;

        lock (sync)
        {
            var id = (req.SessionId, req.SentenceId);
            if (latest.TryGetValue(id, out var prev)) CancelWorkLocked(prev);
            latest[id] = work = new(req);

            if (cache.TryGet(req.CacheKey, out var value)) cached = value;
            else if (inFlight.TryGetValue(req.CacheKey, out var shared))
            {
                shared.Subs.Add(work);
                work.Shared = shared;
                if (shared.Text.Length > 0)
                {
                    streamText = shared.Text.ToString();
                    streamMs = shared.FirstTokenMs ?? Math.Max(1, shared.Sw.ElapsedMilliseconds);
                }
            }
            else
            {
                shared = new(req);
                shared.Subs.Add(work);
                work.Shared = shared;
                inFlight[req.CacheKey] = toStart = shared;
            }
        }

        if (cached != null) { Publish(work, TranslationUpdateKind.Completed, cached, null, 0); return; }
        if (streamText != null) Publish(work, TranslationUpdateKind.Text, streamText, null, streamMs);
        if (toStart != null) _ = RunSharedAsync(toStart);
    }

    public void CancelSentence(Guid sessionId, long sentenceId)
    {
        lock (sync)
            if (latest.Remove((sessionId, sentenceId), out var work)) CancelWorkLocked(work);
    }

    public void CancelAll()
    {
        lock (sync)
        {
            foreach (var w in latest.Values) w.IsCanceled = true;
            latest.Clear();
            foreach (var s in inFlight.Values) { s.Subs.Clear(); s.Cancel(); }
            inFlight.Clear();
        }
    }

    private void CancelWorkLocked(Work work)
    {
        work.IsCanceled = true;
        if (work.Shared is not { } s) return;
        work.Shared = null;
        s.Subs.Remove(work);
        if (s.Subs.Count == 0)
        {
            if (inFlight.TryGetValue(s.Request.CacheKey, out var cur) && ReferenceEquals(cur, s))
                inFlight.Remove(s.Request.CacheKey);
            s.Cancel();
        }
    }

    private async Task RunSharedAsync(Shared s)
    {
        bool entered = false;
        try
        {
            await activeRequests.WaitAsync(s.Token);
            entered = true;
            bool terminal = false;

            await foreach (var u in translateFunc(s.Request, s.Token).WithCancellation(s.Token))
            {
                if (s.Token.IsCancellationRequested) return;
                if (u.Kind == TranslationUpdateKind.Text)
                {
                    long firstMs;
                    lock (sync) firstMs = s.FirstTokenMs ??= Math.Max(1, s.Sw.ElapsedMilliseconds);
                    PublishShared(s, TranslationUpdateKind.Text, u.Text, null, firstMs);
                }
                else if (u.Kind == TranslationUpdateKind.Completed)
                {
                    terminal = true;
                    string finalText;
                    lock (sync) { if (u.Text.Length > 0) s.Text.Append(u.Text); finalText = s.Text.ToString(); }
                    long totalMs = Math.Max(1, s.Sw.ElapsedMilliseconds);
                    if (string.IsNullOrWhiteSpace(finalText))
                        PublishShared(s, TranslationUpdateKind.Incomplete, "", "The translation completed without producing any text.", totalMs);
                    else
                    {
                        cache.Set(s.Request.CacheKey, finalText);
                        PublishShared(s, TranslationUpdateKind.Completed, "", null, totalMs);
                    }
                }
                else if (u.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
                {
                    terminal = true;
                    PublishShared(s, u.Kind, "", u.Error, s.Sw.ElapsedMilliseconds);
                }
            }

            if (!s.Token.IsCancellationRequested && !terminal)
                PublishShared(s, TranslationUpdateKind.Incomplete, "", "The translation stream ended before completion.", s.Sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (s.Token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!s.Token.IsCancellationRequested) PublishShared(s, TranslationUpdateKind.Failed, "", ex.Message, s.Sw.ElapsedMilliseconds);
        }
        finally
        {
            if (entered) activeRequests.Release();
            lock (sync)
            {
                if (inFlight.TryGetValue(s.Request.CacheKey, out var cur) && ReferenceEquals(cur, s))
                    inFlight.Remove(s.Request.CacheKey);
                foreach (var sub in s.Subs) if (ReferenceEquals(sub.Shared, s)) sub.Shared = null;
                s.Subs.Clear();
                s.DisposeCts();
            }
        }
    }

    private void PublishShared(Shared s, TranslationUpdateKind kind, string delta, string? error, long elapsedMs)
    {
        List<Work> subs;
        string text;
        lock (sync)
        {
            if (s.IsDisposed || s.Token.IsCancellationRequested) return;
            if (delta.Length > 0) s.Text.Append(delta);
            text = s.Text.ToString();
            subs = s.Subs.Where(w => !w.IsCanceled).ToList();
        }
        foreach (var w in subs) Publish(w, kind, text, error, elapsedMs);
    }

    private void Publish(Work w, TranslationUpdateKind kind, string text, string? error, long elapsedMs)
    {
        lock (sync)
            if (w.IsCanceled || !latest.TryGetValue((w.Request.SessionId, w.Request.SentenceId), out var cur) || !ReferenceEquals(cur, w))
                return;
        Updated?.Invoke(new(w.Request, kind, text, error, elapsedMs));
    }

    private sealed class Shared(TranslationRequest request)
    {
        private readonly CancellationTokenSource cts = new();
        public TranslationRequest Request { get; } = request;
        public CancellationToken Token => cts.Token;
        public List<Work> Subs { get; } = [];
        public StringBuilder Text { get; } = new();
        public Stopwatch Sw { get; } = Stopwatch.StartNew();
        public long? FirstTokenMs { get; set; }
        public bool IsDisposed { get; private set; }

        public void Cancel() { if (!IsDisposed) { try { cts.Cancel(); } catch (ObjectDisposedException) { } } }
        public void DisposeCts() { if (IsDisposed) return; IsDisposed = true; cts.Dispose(); }
    }

    private sealed class Work(TranslationRequest request)
    {
        public TranslationRequest Request { get; } = request;
        public Shared? Shared { get; set; }
        public bool IsCanceled { get; set; }
    }
}
