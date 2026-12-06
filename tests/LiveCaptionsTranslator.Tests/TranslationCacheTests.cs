using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.Tests;

public sealed class TranslationCacheTests
{
    [Fact]
    public void EvictsLeastRecentlyUsedEntryAtCapacity()
    {
        var cache = new TranslationCache();
        cache.Set("first", "one");

        for (int i = 1; i < TranslationCache.Capacity + 1; i++)
            cache.Set($"key-{i}", $"value-{i}");

        Assert.False(cache.TryGet("first", out _));
        Assert.True(cache.TryGet($"key-{TranslationCache.Capacity}", out var newest));
        Assert.Equal($"value-{TranslationCache.Capacity}", newest);
    }

    [Fact]
    public void ExpiresEntriesAfterLifetimeUsingControlledClock()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var cache = new TranslationCache(
            capacity: 8,
            entryLifetime: TimeSpan.FromSeconds(30),
            clock: () => now);

        cache.Set("greeting", "你好");
        Assert.True(cache.TryGet("greeting", out var hit));
        Assert.Equal("你好", hit);

        now = now.AddSeconds(31);
        Assert.False(cache.TryGet("greeting", out _));
    }

    [Fact]
    public void IgnoresWhitespaceValues()
    {
        var cache = new TranslationCache();
        cache.Set("blank", "   ");

        Assert.False(cache.TryGet("blank", out _));
    }
}
