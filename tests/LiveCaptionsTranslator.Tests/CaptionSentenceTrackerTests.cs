using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.Tests;

public sealed class CaptionSentenceTrackerTests
{
    [Fact]
    public void KeepsSentenceIdentityDuringIncrementalGrowthWithoutSourceReset()
    {
        var tracker = new CaptionSentenceTracker();

        var tick1 = tracker.Update("Hello");
        var tick2 = tracker.Update("Hello world");
        var tick3 = tracker.Update("Hello world.");

        Assert.False(tick1.SourceReset);
        Assert.False(tick2.SourceReset);
        Assert.False(tick3.SourceReset);

        Assert.Single(tick3.Sentences);
        Assert.Equal(tick1.Sentences[0].Id, tick2.Sentences[0].Id);
        Assert.Equal(tick1.Sentences[0].Id, tick3.Sentences[0].Id);
        Assert.Equal(1, tick1.Sentences[0].Revision);
        Assert.Equal(2, tick2.Sentences[0].Revision);
        Assert.Equal(3, tick3.Sentences[0].Revision);
        Assert.False(tick2.Sentences[0].IsFinal);
        Assert.True(tick3.Sentences[0].IsFinal);
    }

    [Fact]
    public void KeepsSentenceIdentityWhenCaptionIsRevised()
    {
        var tracker = new CaptionSentenceTracker();

        var first = tracker.Update("Hello.");
        var firstId = first.Sentences[0].Id;

        var appended = tracker.Update("Hello. world");
        var revised = tracker.Update("Hello! world");

        Assert.False(revised.SourceReset);
        Assert.Equal(firstId, appended.Sentences[0].Id);
        Assert.Equal(firstId, revised.Sentences[0].Id);
        Assert.Equal(2, revised.Sentences[0].Revision);
        Assert.Equal(appended.Sentences[1].Id, revised.Sentences[1].Id);
        Assert.True(revised.Sentences[0].Changed);
        Assert.False(revised.Sentences[1].IsFinal);
    }

    [Fact]
    public void PreservesSentenceIdentityWhenEarlierSentenceScrollsOff()
    {
        var tracker = new CaptionSentenceTracker();

        var initial = tracker.Update("First sentence. Second");
        long secondId = initial.Sentences[1].Id;

        var scrolled = tracker.Update("Second sentence continues");

        Assert.False(scrolled.SourceReset);
        Assert.Single(scrolled.Sentences);
        Assert.Equal(secondId, scrolled.Sentences[0].Id);
        Assert.Equal(2, scrolled.Sentences[0].Revision);
    }

    [Fact]
    public void DetectsTrueSourceResetForUnrelatedCaptionReplacement()
    {
        var tracker = new CaptionSentenceTracker();

        tracker.Update("Good morning everyone.");
        var reset = tracker.Update("Welcome to the evening broadcast.");

        Assert.True(reset.SourceReset);
    }

    [Fact]
    public void GivesRepeatedSentencesDifferentIdentitiesByPosition()
    {
        var tracker = new CaptionSentenceTracker();

        var snapshot = tracker.Update("Again. Again.");

        Assert.Equal(2, snapshot.Sentences.Count);
        Assert.NotEqual(snapshot.Sentences[0].Id, snapshot.Sentences[1].Id);
    }

    [Fact]
    public void ReplaceNewlinesHandlesBlankLinesSafely()
    {
        string normalized = TextUtil.ReplaceNewlines("\nHello\n\nWorld\n", TextUtil.MEDIUM_THRESHOLD);

        Assert.Contains("Hello", normalized);
        Assert.Contains("World", normalized);
    }

    [Fact]
    public void SoftSplitsLongRunOnAtCommaAndKeepsSplitPointStableAcrossTicks()
    {
        var tracker = new CaptionSentenceTracker();

        var tick1 = tracker.Update("Today we are going to talk about the new architecture, and how");
        Assert.Single(tick1.Sentences);
        long firstId = tick1.Sentences[0].Id;

        var tick2 = tracker.Update(
            "Today we are going to talk about the new architecture, and how it improves latency for captions");
        Assert.False(tick2.SourceReset);
        Assert.Equal(2, tick2.Sentences.Count);
        Assert.Equal(firstId, tick2.Sentences[0].Id);
        Assert.Equal("Today we are going to talk about the new architecture,", tick2.Sentences[0].Text);
        Assert.True(tick2.Sentences[0].IsFinal);
        Assert.Equal("and how it improves latency for captions", tick2.Sentences[1].Text);
        Assert.False(tick2.Sentences[1].IsFinal);
        long secondId = tick2.Sentences[1].Id;

        var tick3 = tracker.Update(
            "Today we are going to talk about the new architecture, and how it improves latency for captions in real time");
        Assert.False(tick3.SourceReset);
        Assert.Equal(2, tick3.Sentences.Count);
        Assert.Equal(firstId, tick3.Sentences[0].Id);
        Assert.False(tick3.Sentences[0].Changed);
        Assert.Equal(secondId, tick3.Sentences[1].Id);
        Assert.True(tick3.Sentences[1].Changed);
    }

    [Fact]
    public void SoftSplitsVeryLongPunctuationFreeRunOnAtWordBoundaryStably()
    {
        var tracker = new CaptionSentenceTracker();
        string baseLong =
            "This speaker keeps talking very quickly without any punctuation at all so the live caption buffer keeps growing longer and longer until we need a clean boundary split right here";

        var tick1 = tracker.Update(baseLong);
        Assert.Equal(2, tick1.Sentences.Count);
        Assert.True(tick1.Sentences[0].IsFinal);
        long firstId = tick1.Sentences[0].Id;
        string firstChunk = tick1.Sentences[0].Text;

        var tick2 = tracker.Update(baseLong + " and keeps going");
        Assert.False(tick2.SourceReset);
        Assert.Equal(2, tick2.Sentences.Count);
        Assert.Equal(firstId, tick2.Sentences[0].Id);
        Assert.Equal(firstChunk, tick2.Sentences[0].Text);
        Assert.False(tick2.Sentences[0].Changed);
    }

    [Fact]
    public void PreservesDecimalsThousandsAndDomainsThroughNormalizeAndSplit()
    {
        var tracker = new CaptionSentenceTracker();
        string normalized = TextUtil.NormalizeCaption(
            "Pi is 3.14 and costs 1,000 dollars on github.com today. Version v2.0 ships now!");

        var snap = tracker.Update(normalized);
        Assert.Equal(2, snap.Sentences.Count);
        Assert.Equal("Pi is 3.14 and costs 1,000 dollars on github.com today.", snap.Sentences[0].Text);
        Assert.True(snap.Sentences[0].IsFinal);
        Assert.Equal("Version v2.0 ships now!", snap.Sentences[1].Text);
        Assert.True(snap.Sentences[1].IsFinal);
    }

    [Fact]
    public void DoesNotSplitCommonAbbreviationsOrPrematurelyFinalizeTrailingTitle()
    {
        var tracker = new CaptionSentenceTracker();

        var partial = tracker.Update("Please ask Dr.");
        Assert.Single(partial.Sentences);
        Assert.False(partial.Sentences[0].IsFinal);

        var full = tracker.Update("Please ask Dr. Smith vs. Prof. Lee, e.g. in Fig. 2. Next sentence.");
        Assert.Equal(2, full.Sentences.Count);
        Assert.Equal("Please ask Dr. Smith vs. Prof. Lee, e.g. in Fig. 2.", full.Sentences[0].Text);
        Assert.True(full.Sentences[0].IsFinal);
        Assert.Equal("Next sentence.", full.Sentences[1].Text);
    }

    [Fact]
    public void HandlesEllipsisAndClusteredPunctuationWithoutOrphanTokens()
    {
        var tracker = new CaptionSentenceTracker();

        var hesitation = tracker.Update(TextUtil.NormalizeCaption("Wait... really?! Yes!!"));
        Assert.Equal(2, hesitation.Sentences.Count);
        Assert.Equal("Wait... really?!", hesitation.Sentences[0].Text);
        Assert.Equal("Yes!!", hesitation.Sentences[1].Text);

        var newTopic = tracker.Update(TextUtil.NormalizeCaption("Well... Next topic."));
        Assert.Equal(2, newTopic.Sentences.Count);
        Assert.Equal("Well...", newTopic.Sentences[0].Text);
        Assert.Equal("Next topic.", newTopic.Sentences[1].Text);
    }
}
