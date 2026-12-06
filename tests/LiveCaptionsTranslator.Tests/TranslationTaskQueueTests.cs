using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.Tests;

public sealed class TranslationTaskQueueTests
{
    [Fact]
    public async Task SupersedingRevisionCancelsInFlightRequestAndIgnoresLateResults()
    {
        var rev1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rev1Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRev1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rev2Done = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new ConcurrentQueue<TranslationTaskUpdate>();

        async IAsyncEnumerable<TranslationUpdate> FakeTranslate(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (request.Revision == 1)
            {
                using var registration = token.Register(() => rev1Canceled.TrySetResult());
                rev1Started.TrySetResult();
                await releaseRev1.Task;
                // Intentionally ignore cancellation and emit stale output.
                yield return new TranslationUpdate(TranslationUpdateKind.Text, "STALE");
                yield return new TranslationUpdate(TranslationUpdateKind.Completed);
                yield break;
            }

            yield return new TranslationUpdate(TranslationUpdateKind.Text, "FRESH");
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
        }

        var queue = new TranslationTaskQueue(FakeTranslate, new TranslationCache(), maxConcurrency: 2);
        queue.Updated += update =>
        {
            updates.Enqueue(update);
            if (update.Request.Revision == 2 && update.Kind == TranslationUpdateKind.Completed)
                rev2Done.TrySetResult(update);
        };

        var sessionId = Guid.NewGuid();
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 1, revision: 1, text: "Hel"));
        await rev1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        queue.Enqueue(CreateRequest(sessionId, sentenceId: 1, revision: 2, text: "Hello"));

        await rev1Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var completed = await rev2Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("FRESH", completed.Text);

        releaseRev1.TrySetResult();
        await Task.Delay(50);

        Assert.DoesNotContain(updates, item => item.Request.Revision == 1);
    }

    [Fact]
    public async Task CoalescesInFlightRequestsAndKeepsSharedAliveWhileOneSubscriberRemains()
    {
        int providerCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<TranslationUpdate> FakeTranslate(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref providerCalls);
            using var registration = token.Register(() => canceled.TrySetResult());
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return new TranslationUpdate(TranslationUpdateKind.Text, "重复句");
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
        }

        var queue = new TranslationTaskQueue(FakeTranslate, new TranslationCache(), maxConcurrency: 2);
        queue.Updated += update =>
        {
            if (update.Request.SentenceId == 2 && update.Kind == TranslationUpdateKind.Completed)
                secondCompleted.TrySetResult(update);
        };

        var sessionId = Guid.NewGuid();
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 1, revision: 1, text: "Same sentence."));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 2, revision: 1, text: "Same sentence."));

        Assert.Equal(1, Volatile.Read(ref providerCalls));

        // Cancel subscriber 1; subscriber 2 is still active so shared request must NOT cancel.
        queue.CancelSentence(sessionId, sentenceId: 1);
        Assert.False(canceled.Task.IsCompleted);

        release.TrySetResult();
        var done = await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("重复句", done.Text);
        Assert.Equal(1, Volatile.Read(ref providerCalls));
    }

    [Fact]
    public async Task DoesNotCacheFailedOrEmptyTranslations()
    {
        int calls = 0;
        var firstFinished = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinished = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<TranslationUpdate> FakeTranslate(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token)
        {
            int attempt = Interlocked.Increment(ref calls);
            await Task.Yield();
            if (attempt == 1)
            {
                yield return new TranslationUpdate(TranslationUpdateKind.Completed);
                yield break;
            }
            yield return new TranslationUpdate(TranslationUpdateKind.Text, "成功译文");
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
        }

        var queue = new TranslationTaskQueue(FakeTranslate, new TranslationCache());
        queue.Updated += update =>
        {
            if (update.Request.SentenceId == 1 && update.Kind == TranslationUpdateKind.Incomplete)
                firstFinished.TrySetResult(update);
            if (update.Request.SentenceId == 2 && update.Kind == TranslationUpdateKind.Completed)
                secondFinished.TrySetResult(update);
        };

        var sessionId = Guid.NewGuid();
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 1, revision: 1, text: "Hello"));
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        queue.Enqueue(CreateRequest(sessionId, sentenceId: 2, revision: 1, text: "Hello"));
        var second = await secondFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal("成功译文", second.Text);
    }

    [Fact]
    public async Task StreamingTextUpdatesAndJoinedSubscribersReceivePositiveLatency()
    {
        var chunk1Sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChunk2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub1FirstText = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub2FirstText = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub2Completed = new TaskCompletionSource<TranslationTaskUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<TranslationUpdate> FakeStream(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(15, token);
            yield return new TranslationUpdate(TranslationUpdateKind.Text, "第一段");
            chunk1Sent.TrySetResult();
            await releaseChunk2.Task.WaitAsync(token);
            yield return new TranslationUpdate(TranslationUpdateKind.Text, "第二段");
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
        }

        var queue = new TranslationTaskQueue(FakeStream, new TranslationCache(), maxConcurrency: 2);
        queue.Updated += update =>
        {
            if (update.Request.SentenceId == 1 && update.Kind == TranslationUpdateKind.Text)
                sub1FirstText.TrySetResult(update);
            if (update.Request.SentenceId == 2 && update.Kind == TranslationUpdateKind.Text)
                sub2FirstText.TrySetResult(update);
            if (update.Request.SentenceId == 2 && update.Kind == TranslationUpdateKind.Completed)
                sub2Completed.TrySetResult(update);
        };

        var sessionId = Guid.NewGuid();
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 1, revision: 1, text: "Stream latency test"));
        var first = await sub1FirstText.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(first.ElapsedMilliseconds >= 1);

        await chunk1Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Enqueue(CreateRequest(sessionId, sentenceId: 2, revision: 1, text: "Stream latency test"));
        var joined = await sub2FirstText.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(joined.ElapsedMilliseconds >= 1);

        releaseChunk2.TrySetResult();
        var done = await sub2Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(done.ElapsedMilliseconds >= first.ElapsedMilliseconds);
    }

    private static TranslationRequest CreateRequest(Guid sessionId, long sentenceId, int revision, string text)
    {
        var settings = new TranslationSettingsSnapshot(
            "OpenAI",
            0,
            "zh-CN",
            "Translate to {0}",
            false,
            "gpt-4o-mini",
            0.2,
            "",
            "https://api.openai.com/v1",
            0,
            OpenAIProtocol.ChatCompletions,
            true,
            1,
            new Dictionary<string, string>());
        return new TranslationRequest(
            sessionId,
            sentenceId,
            revision,
            text,
            true,
            Array.Empty<TranslationContext>(),
            settings);
    }
}
