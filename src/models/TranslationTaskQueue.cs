using System.Diagnostics;
using System.Text;

using LiveCaptionsTranslator.apis;

namespace LiveCaptionsTranslator.models
{
    public sealed record TranslationTaskUpdate(
        TranslationRequest Request,
        TranslationUpdateKind Kind,
        string Text,
        string? Error = null,
        long ElapsedMilliseconds = 0);

    public sealed class TranslationTaskQueue
    {
        private readonly object sync = new();
        private readonly Dictionary<(Guid, long), TranslationWork> latest = new();
        private readonly Dictionary<string, SharedTranslation> inFlight = new(StringComparer.Ordinal);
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

        public void Enqueue(TranslationRequest request)
        {
            TranslationWork work;
            SharedTranslation? sharedToStart = null;
            string? cachedText = null, existingStreamText = null;
            long existingStreamLatency = 0;

            lock (sync)
            {
                var id = (request.SessionId, request.SentenceId);
                if (latest.TryGetValue(id, out var prev))
                    CancelWorkLocked(prev);

                work = new TranslationWork(request);
                latest[id] = work;

                if (cache.TryGet(request.CacheKey, out var value))
                {
                    cachedText = value;
                }
                else if (inFlight.TryGetValue(request.CacheKey, out var shared))
                {
                    shared.Subscribers.Add(work);
                    work.Shared = shared;
                    if (shared.Text.Length > 0)
                    {
                        existingStreamText = shared.Text.ToString();
                        existingStreamLatency = shared.FirstTokenMs ?? Math.Max(1, shared.Stopwatch.ElapsedMilliseconds);
                    }
                }
                else
                {
                    shared = new SharedTranslation(request);
                    shared.Subscribers.Add(work);
                    work.Shared = shared;
                    inFlight[request.CacheKey] = shared;
                    sharedToStart = shared;
                }
            }

            if (cachedText != null)
                Publish(work, TranslationUpdateKind.Completed, cachedText, null, 0);
            else
            {
                if (existingStreamText != null)
                    Publish(work, TranslationUpdateKind.Text, existingStreamText, null, existingStreamLatency);
                if (sharedToStart != null)
                    _ = RunSharedAsync(sharedToStart);
            }
        }

        public void CancelSentence(Guid sessionId, long sentenceId)
        {
            lock (sync)
            {
                if (latest.Remove((sessionId, sentenceId), out var work))
                    CancelWorkLocked(work);
            }
        }

        public void CancelAll()
        {
            lock (sync)
            {
                foreach (var w in latest.Values)
                    w.IsCanceled = true;
                latest.Clear();
                foreach (var s in inFlight.Values)
                {
                    s.Subscribers.Clear();
                    s.Cancel();
                }
                inFlight.Clear();
            }
        }

        private void CancelWorkLocked(TranslationWork work)
        {
            work.IsCanceled = true;
            var shared = work.Shared;
            if (shared == null)
                return;
            work.Shared = null;
            shared.Subscribers.Remove(work);
            if (shared.Subscribers.Count == 0)
            {
                if (inFlight.TryGetValue(shared.Request.CacheKey, out var cur) && ReferenceEquals(cur, shared))
                    inFlight.Remove(shared.Request.CacheKey);
                shared.Cancel();
            }
        }

        private async Task RunSharedAsync(SharedTranslation shared)
        {
            bool entered = false;
            var sw = shared.Stopwatch;
            try
            {
                await activeRequests.WaitAsync(shared.Token);
                entered = true;
                bool terminal = false;

                await foreach (var update in translateFunc(shared.Request, shared.Token).WithCancellation(shared.Token))
                {
                    if (shared.Token.IsCancellationRequested)
                        return;

                    if (update.Kind == TranslationUpdateKind.Text)
                    {
                        long firstMs;
                        lock (sync) firstMs = shared.FirstTokenMs ??= Math.Max(1, sw.ElapsedMilliseconds);
                        PublishShared(shared, TranslationUpdateKind.Text, update.Text, null, firstMs);
                    }
                    else if (update.Kind == TranslationUpdateKind.Completed)
                    {
                        terminal = true;
                        string finalText;
                        lock (sync)
                        {
                            if (update.Text.Length > 0)
                                shared.Text.Append(update.Text);
                            finalText = shared.Text.ToString();
                        }
                        long totalMs = Math.Max(1, sw.ElapsedMilliseconds);
                        if (string.IsNullOrWhiteSpace(finalText))
                            PublishShared(shared, TranslationUpdateKind.Incomplete, "", "The translation completed without producing any text.", totalMs);
                        else
                        {
                            cache.Set(shared.Request.CacheKey, finalText);
                            PublishShared(shared, TranslationUpdateKind.Completed, "", null, totalMs);
                        }
                    }
                    else if (update.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
                    {
                        terminal = true;
                        PublishShared(shared, update.Kind, "", update.Error, sw.ElapsedMilliseconds);
                    }
                }

                if (!shared.Token.IsCancellationRequested && !terminal)
                    PublishShared(shared, TranslationUpdateKind.Incomplete, "", "The translation stream ended before completion.", sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (shared.Token.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                if (!shared.Token.IsCancellationRequested)
                    PublishShared(shared, TranslationUpdateKind.Failed, "", ex.Message, sw.ElapsedMilliseconds);
            }
            finally
            {
                if (entered)
                    activeRequests.Release();
                CleanupShared(shared);
            }
        }

        private void CleanupShared(SharedTranslation shared)
        {
            lock (sync)
            {
                if (inFlight.TryGetValue(shared.Request.CacheKey, out var cur) && ReferenceEquals(cur, shared))
                    inFlight.Remove(shared.Request.CacheKey);
                foreach (var sub in shared.Subscribers)
                {
                    if (ReferenceEquals(sub.Shared, shared))
                        sub.Shared = null;
                }
                shared.Subscribers.Clear();
                shared.DisposeCancellation();
            }
        }

        private void PublishShared(SharedTranslation shared, TranslationUpdateKind kind, string delta, string? error, long elapsedMs)
        {
            List<TranslationWork> subscribers;
            string snapshotText;
            lock (sync)
            {
                if (shared.IsDisposed || shared.Token.IsCancellationRequested)
                    return;
                if (delta.Length > 0)
                    shared.Text.Append(delta);
                snapshotText = shared.Text.ToString();
                subscribers = shared.Subscribers.Where(w => !w.IsCanceled).ToList();
            }
            foreach (var work in subscribers)
                Publish(work, kind, snapshotText, error, elapsedMs);
        }

        private void Publish(TranslationWork work, TranslationUpdateKind kind, string text, string? error, long elapsedMs)
        {
            lock (sync)
            {
                if (work.IsCanceled || !latest.TryGetValue((work.Request.SessionId, work.Request.SentenceId), out var cur) || !ReferenceEquals(cur, work))
                    return;
            }
            Updated?.Invoke(new TranslationTaskUpdate(work.Request, kind, text, error, elapsedMs));
        }

        private sealed class SharedTranslation(TranslationRequest request)
        {
            private readonly CancellationTokenSource cts = new();
            public TranslationRequest Request { get; } = request;
            public CancellationToken Token => cts.Token;
            public List<TranslationWork> Subscribers { get; } = [];
            public StringBuilder Text { get; } = new();
            public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();
            public long? FirstTokenMs { get; set; }
            public bool IsDisposed { get; private set; }

            public void Cancel()
            {
                if (!IsDisposed)
                {
                    try { cts.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }

            public void DisposeCancellation()
            {
                if (IsDisposed)
                    return;
                IsDisposed = true;
                cts.Dispose();
            }
        }

        private sealed class TranslationWork(TranslationRequest request)
        {
            public TranslationRequest Request { get; } = request;
            public SharedTranslation? Shared { get; set; }
            public bool IsCanceled { get; set; }
        }
    }
}
