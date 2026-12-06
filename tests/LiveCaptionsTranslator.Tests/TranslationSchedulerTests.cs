using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.Tests;

public sealed class TranslationSchedulerTests
{
    [Fact]
    public void FastSpeechDoesNotCancelInFlightDraftAndRelaysAccumulatedWordsOnFinish()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "Today we", IsFinal: false, Changed: true), t0);

        var firstWork = Dequeue(scheduler, t0, throttle, contextAware: false);
        Assert.Empty(firstWork.Cancellations);
        var rev1 = Assert.Single(firstWork.RequestsToStart);
        Assert.Equal(1, rev1.Revision);

        // Speaker keeps talking rapidly past throttle while Rev 1 is still in flight.
        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "Today we are", IsFinal: false, Changed: true), t0.AddMilliseconds(150));
        scheduler.ScheduleSentence(new CaptionSentence(1, 3, "Today we are going to talk", IsFinal: false, Changed: true), t0.AddMilliseconds(350));

        var duringFlight = Dequeue(scheduler, t0.AddMilliseconds(400), throttle, contextAware: false);
        Assert.Empty(duringFlight.Cancellations);
        Assert.Empty(duringFlight.RequestsToStart);

        // Rev 1 output arrives even though latest revision is already 3: must still be displayable!
        Assert.True(scheduler.CanDisplayUpdate(rev1, markAsDisplayed: true));
        Assert.False(scheduler.CanCommitFinal(rev1));

        // Rev 1 finishes at 500ms -> scheduler immediately relays Rev 3 with all accumulated words.
        scheduler.FinishRequest(rev1);
        var relayWork = Dequeue(scheduler, t0.AddMilliseconds(500), throttle, contextAware: false);
        Assert.Empty(relayWork.Cancellations);
        var rev3 = Assert.Single(relayWork.RequestsToStart);
        Assert.Equal(3, rev3.Revision);
        Assert.Equal("Today we are going to talk", rev3.Text);

        // Once Rev 3 displays, any stale Rev 1 update is strictly rejected.
        Assert.True(scheduler.CanDisplayUpdate(rev3, markAsDisplayed: true));
        Assert.False(scheduler.CanDisplayUpdate(rev1, markAsDisplayed: false));
    }

    [Fact]
    public void FinalizationWithNewerTextImmediatelyPreemptsInFlightDraft()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "Today we", IsFinal: false, Changed: true), t0);
        var rev1 = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: false).RequestsToStart);

        // Sentence ends with a period while Rev 1 draft is still in flight.
        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "Today we begin.", IsFinal: true, Changed: true), t0.AddMilliseconds(100));
        var finalWork = Dequeue(scheduler, t0.AddMilliseconds(100), throttle, contextAware: false);

        Assert.Single(finalWork.Cancellations);
        var rev2 = Assert.Single(finalWork.RequestsToStart);
        Assert.Equal(2, rev2.Revision);
        Assert.True(rev2.IsFinal);
        Assert.True(scheduler.CanCommitFinal(rev2));
        Assert.False(scheduler.CanCommitFinal(rev1));
    }

    [Fact]
    public void StalledDraftIsPreemptedAfterTimeout()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "Hello world", IsFinal: false, Changed: true), t0);
        _ = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: false).RequestsToStart);

        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "Hello world again", IsFinal: false, Changed: true), t0.AddMilliseconds(500));
        Assert.Empty(Dequeue(scheduler, t0.AddMilliseconds(1000), throttle, contextAware: false).RequestsToStart);

        var stalledWork = Dequeue(
            scheduler,
            t0 + TranslationScheduler.DraftStallPreemptTimeout,
            throttle,
            contextAware: false);
        Assert.Single(stalledWork.Cancellations);
        var rev2 = Assert.Single(stalledWork.RequestsToStart);
        Assert.Equal(2, rev2.Revision);
    }

    [Fact]
    public void WithoutContextAwareLiveSentenceRunsConcurrentlyWithFinalizingEarlierSentence()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "First sentence.", IsFinal: true, Changed: true), t0);
        var first = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: false).RequestsToStart);
        Assert.Equal(1, first.SentenceId);

        // Sentence 2 starts while Sentence 1 is still finalizing.
        scheduler.SetCurrentSentence(2);
        scheduler.ScheduleSentence(new CaptionSentence(2, 1, "Second starts", IsFinal: false, Changed: true), t0.AddMilliseconds(50));

        // Without ContextAware: Sentence 2 starts immediately in slot 2.
        var secondWork = Dequeue(scheduler, t0.AddMilliseconds(50), throttle, contextAware: false);
        var second = Assert.Single(secondWork.RequestsToStart);
        Assert.Equal(2, second.SentenceId);
    }

    [Fact]
    public void WithContextAwareLaterSentenceWaitsForEarlierSentence()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "First sentence.", IsFinal: true, Changed: true), t0);
        var first = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: true).RequestsToStart);

        scheduler.SetCurrentSentence(2);
        scheduler.ScheduleSentence(new CaptionSentence(2, 1, "Second starts", IsFinal: false, Changed: true), t0.AddMilliseconds(50));

        var blocked = Dequeue(scheduler, t0.AddMilliseconds(50), throttle, contextAware: true);
        Assert.Empty(blocked.RequestsToStart);

        scheduler.FinishRequest(first);
        var unblocked = Dequeue(scheduler, t0.AddMilliseconds(100), throttle, contextAware: true);
        var second = Assert.Single(unblocked.RequestsToStart);
        Assert.Equal(2, second.SentenceId);
    }

    [Fact]
    public void SingleWordWaitsBrieflyBeforeFirstDraftWhileClausePunctuationTriggersFaster()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(400);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "Hello", IsFinal: false, Changed: true), t0);

        // Single word waits briefly for a second word before firing.
        Assert.Empty(Dequeue(scheduler, t0.AddMilliseconds(50), throttle, contextAware: false).RequestsToStart);

        // After InitialDraftDelay (180ms), fires even if still a single word.
        var rev1 = Assert.Single(Dequeue(scheduler, t0 + TranslationScheduler.InitialDraftDelay, throttle, contextAware: false).RequestsToStart);
        scheduler.FinishRequest(rev1);

        // Comma/clause punctuation triggers after ClauseTriggerMinInterval (150ms) instead of full 400ms throttle.
        var tAfter = t0 + TranslationScheduler.InitialDraftDelay + TranslationScheduler.ClauseTriggerMinInterval;
        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "Hello everyone,", IsFinal: false, Changed: true), tAfter);
        var rev2 = Assert.Single(Dequeue(scheduler, tAfter, throttle, contextAware: false).RequestsToStart);
        Assert.Equal(2, rev2.Revision);
    }

    [Fact]
    public void NeutralPeriodFinalizationReusesCompletedDraftWithoutRedundantRequest()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "I found a lake", IsFinal: false, Changed: true), t0);
        var rev1 = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: false).RequestsToStart);

        scheduler.RecordCompletedTranslation(rev1, "我找到了一片湖。", elapsedMilliseconds: 360);
        scheduler.FinishRequest(rev1);

        // Appending only a period should reuse the completed draft immediately (0 extra requests).
        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "I found a lake.", IsFinal: true, Changed: true), t0.AddMilliseconds(400));
        var finalWork = Dequeue(scheduler, t0.AddMilliseconds(400), throttle, contextAware: false);

        Assert.Empty(finalWork.Cancellations);
        Assert.Empty(finalWork.RequestsToStart);
        var reused = Assert.Single(finalWork.ReusedCompletions);
        Assert.Equal(2, reused.Request.Revision);
        Assert.True(reused.Request.IsFinal);
        Assert.Equal("我找到了一片湖。", reused.TranslatedText);
        Assert.Equal(360, reused.ElapsedMilliseconds);
    }

    [Fact]
    public void QuestionMarkFinalizationRetranslatesInsteadOfReusingStatementDraft()
    {
        var scheduler = new TranslationScheduler();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = TimeSpan.FromMilliseconds(300);

        scheduler.SetCurrentSentence(1);
        scheduler.ScheduleSentence(new CaptionSentence(1, 1, "You ready", IsFinal: false, Changed: true), t0);
        var rev1 = Assert.Single(Dequeue(scheduler, t0, throttle, contextAware: false).RequestsToStart);

        scheduler.RecordCompletedTranslation(rev1, "你准备好了", elapsedMilliseconds: 310);
        scheduler.FinishRequest(rev1);

        // Adding "?" changes sentence mood, so it must re-translate.
        scheduler.ScheduleSentence(new CaptionSentence(1, 2, "You ready?", IsFinal: true, Changed: true), t0.AddMilliseconds(400));
        var finalWork = Dequeue(scheduler, t0.AddMilliseconds(400), throttle, contextAware: false);

        Assert.Empty(finalWork.ReusedCompletions);
        var rev2 = Assert.Single(finalWork.RequestsToStart);
        Assert.Equal("You ready?", rev2.Text);
    }

    private static ScheduledWork Dequeue(
        TranslationScheduler scheduler,
        DateTimeOffset now,
        TimeSpan throttle,
        bool contextAware)
    {
        return scheduler.DequeueNextWork(
            now,
            throttle,
            contextAware,
            (_, _) => Array.Empty<TranslationContext>(),
            () => new TranslationSettingsSnapshot(
                "OpenAI",
                0,
                "zh-CN",
                "Translate to {0}",
                contextAware,
                "gpt-4o-mini",
                0.2,
                "",
                "https://api.openai.com/v1",
                0,
                OpenAIProtocol.ChatCompletions,
                true,
                1,
                new Dictionary<string, string>()));
    }
}
