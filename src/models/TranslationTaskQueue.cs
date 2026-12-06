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
        private readonly Dictionary<(Guid SessionId, long SentenceId), TranslationWork> latest = new();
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
            this.activeRequests = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
        }

        public void Enqueue(TranslationRequest request)
        {
            TranslationWork work;
            SharedTranslation? sharedToStart = null;
            string? cachedText = null;
            string? existingStreamText = null;
            long existingStreamLatency = 0;

            lock (sync)
            {
                var identity = (request.SessionId, request.SentenceId);
                if (latest.TryGetValue(identity, out var previous))
                    CancelWorkLocked(previous);

                work = new TranslationWork(request);
                latest[identity] = work;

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
                        existingStreamLatency = shared.FirstTokenElapsedMilliseconds ??
                            Math.Max(1, shared.Stopwatch.ElapsedMilliseconds);
                    }
                }
                else
                {
                    shared = new SharedTranslation(request);
                    shared.Subscribers.Add(work);
                    work.Shared = shared;
                    inFlight.Add(request.CacheKey, shared);
                    sharedToStart = shared;
                }
            }

            if (cachedText != null)
            {
                Publish(work, TranslationUpdateKind.Completed, cachedText, null, 0);
                return;
            }

            if (existingStreamText != null)
                Publish(work, TranslationUpdateKind.Text, existingStreamText, null, existingStreamLatency);

            if (sharedToStart != null)
                _ = RunSharedAsync(sharedToStart);
        }

        public void CancelSentence(Guid sessionId, long sentenceId)
        {
            lock (sync)
            {
                var identity = (sessionId, sentenceId);
                if (latest.TryGetValue(identity, out var work))
                {
                    CancelWorkLocked(work);
                    latest.Remove(identity);
                }
            }
        }

        public void CancelAll()
        {
            lock (sync)
            {
                foreach (var work in latest.Values)
                    work.Cancel();
                latest.Clear();

                foreach (var shared in inFlight.Values)
                {
                    shared.Subscribers.Clear();
                    shared.Cancel();
                }
                inFlight.Clear();
            }
        }

        private void CancelWorkLocked(TranslationWork work)
        {
            work.Cancel();
            var shared = work.Shared;
            if (shared == null)
                return;

            work.Shared = null;
            shared.Subscribers.Remove(work);
            if (shared.Subscribers.Count == 0)
            {
                if (inFlight.TryGetValue(shared.Request.CacheKey, out var current) &&
                    ReferenceEquals(current, shared))
                {
                    inFlight.Remove(shared.Request.CacheKey);
                }
                shared.Cancel();
            }
        }

        private async Task RunSharedAsync(SharedTranslation shared)
        {
            bool entered = false;
            var stopwatch = shared.Stopwatch;
            try
            {
                await activeRequests.WaitAsync(shared.Token);
                entered = true;
            }
            catch (OperationCanceledException) when (shared.Token.IsCancellationRequested)
            {
                CleanupShared(shared);
                return;
            }
            catch (ObjectDisposedException)
            {
                CleanupShared(shared);
                return;
            }

            try
            {
                bool completed = false;
                bool terminal = false;
                try
                {
                    await foreach (var update in translateFunc(shared.Request, shared.Token)
                        .WithCancellation(shared.Token))
                    {
                        if (shared.Token.IsCancellationRequested)
                            return;

                        if (update.Kind == TranslationUpdateKind.Text)
                        {
                            long tokenLatency = CaptureFirstTokenLatencyLocked(shared, stopwatch.ElapsedMilliseconds);
                            PublishShared(shared, TranslationUpdateKind.Text, update.Text, null, tokenLatency);
                        }
                        else if (update.Kind == TranslationUpdateKind.Completed)
                        {
                            string finalText = AppendAndReadLocked(shared, update.Text);
                            long totalLatency = Math.Max(1, stopwatch.ElapsedMilliseconds);
                            if (string.IsNullOrWhiteSpace(finalText))
                            {
                                terminal = true;
                                PublishShared(
                                    shared,
                                    TranslationUpdateKind.Incomplete,
                                    string.Empty,
                                    "The translation completed without producing any text.",
                                    totalLatency);
                            }
                            else
                            {
                                completed = true;
                                terminal = true;
                                cache.Set(shared.Request.CacheKey, finalText);
                                PublishShared(
                                    shared,
                                    TranslationUpdateKind.Completed,
                                    string.Empty,
                                    null,
                                    totalLatency);
                            }
                        }
                        else if (update.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
                        {
                            terminal = true;
                            PublishShared(
                                shared,
                                update.Kind,
                                string.Empty,
                                update.Error,
                                stopwatch.ElapsedMilliseconds);
                        }
                    }

                    if (!shared.Token.IsCancellationRequested && !terminal)
                    {
                        PublishShared(
                            shared,
                            TranslationUpdateKind.Incomplete,
                            string.Empty,
                            "The translation stream ended before completion.",
                            stopwatch.ElapsedMilliseconds);
                    }
                    else if (completed && !shared.Token.IsCancellationRequested)
                    {
                        string finalText = ReadTextLocked(shared);
                        if (!string.IsNullOrWhiteSpace(finalText))
                            cache.Set(shared.Request.CacheKey, finalText);
                    }
                }
                catch (OperationCanceledException) when (shared.Token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (!shared.Token.IsCancellationRequested)
                    {
                        PublishShared(
                            shared,
                            TranslationUpdateKind.Failed,
                            string.Empty,
                            ex.Message,
                            stopwatch.ElapsedMilliseconds);
                    }
                }
            }
            finally
            {
                if (entered)
                    activeRequests.Release();
                CleanupShared(shared);
            }
        }

        private long CaptureFirstTokenLatencyLocked(SharedTranslation shared, long elapsedMilliseconds)
        {
            lock (sync)
            {
                shared.FirstTokenElapsedMilliseconds ??= Math.Max(1, elapsedMilliseconds);
                return shared.FirstTokenElapsedMilliseconds.Value;
            }
        }

        private string AppendAndReadLocked(SharedTranslation shared, string delta)
        {
            lock (sync)
            {
                if (delta.Length > 0)
                    shared.Text.Append(delta);
                return shared.Text.ToString();
            }
        }

        private string ReadTextLocked(SharedTranslation shared)
        {
            lock (sync)
                return shared.Text.ToString();
        }

        private void CleanupShared(SharedTranslation shared)
        {
            lock (sync)
            {
                if (inFlight.TryGetValue(shared.Request.CacheKey, out var current) &&
                    ReferenceEquals(current, shared))
                {
                    inFlight.Remove(shared.Request.CacheKey);
                }

                foreach (var subscriber in shared.Subscribers)
                {
                    if (ReferenceEquals(subscriber.Shared, shared))
                        subscriber.Shared = null;
                }
                shared.Subscribers.Clear();
                shared.DisposeCancellation();
            }
        }

        private void PublishShared(
            SharedTranslation shared,
            TranslationUpdateKind kind,
            string delta,
            string? error,
            long elapsedMilliseconds)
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
                subscribers = shared.Subscribers.Where(work => !work.IsCanceled).ToList();
            }

            foreach (var work in subscribers)
                Publish(work, kind, snapshotText, error, elapsedMilliseconds);
        }

        private void Publish(
            TranslationWork work,
            TranslationUpdateKind kind,
            string text,
            string? error,
            long elapsedMilliseconds)
        {
            if (!IsCurrent(work))
                return;

            Updated?.Invoke(new TranslationTaskUpdate(
                work.Request,
                kind,
                text,
                error,
                elapsedMilliseconds));
        }

        private bool IsCurrent(TranslationWork work)
        {
            lock (sync)
            {
                return !work.IsCanceled &&
                    latest.TryGetValue((work.Request.SessionId, work.Request.SentenceId), out var current) &&
                    ReferenceEquals(current, work);
            }
        }

        private sealed class SharedTranslation
        {
            private readonly CancellationTokenSource cancellation = new();
            public TranslationRequest Request { get; }
            public CancellationToken Token => cancellation.Token;
            public List<TranslationWork> Subscribers { get; } = new();
            public StringBuilder Text { get; } = new();
            public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();
            public long? FirstTokenElapsedMilliseconds { get; set; }
            public bool IsDisposed { get; private set; }

            public SharedTranslation(TranslationRequest request)
            {
                Request = request;
            }

            public void Cancel()
            {
                if (IsDisposed)
                    return;
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            public void DisposeCancellation()
            {
                if (IsDisposed)
                    return;
                IsDisposed = true;
                cancellation.Dispose();
            }
        }

        private sealed class TranslationWork
        {
            public TranslationRequest Request { get; }
            public SharedTranslation? Shared { get; set; }
            public bool IsCanceled { get; private set; }

            public TranslationWork(TranslationRequest request)
            {
                Request = request;
            }

            public void Cancel() => IsCanceled = true;
        }
    }
}
