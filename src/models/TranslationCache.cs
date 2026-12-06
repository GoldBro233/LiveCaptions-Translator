namespace LiveCaptionsTranslator.models;

public sealed class TranslationCache(
    int capacity = TranslationCache.Capacity,
    TimeSpan? entryLifetime = null,
    Func<DateTimeOffset>? clock = null)
{
    public const int Capacity = 64;
    public static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(10);

    private readonly object sync = new();
    private readonly Dictionary<string, CacheEntry> entries = new(capacity, StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();
    private readonly int maxEntries = Math.Max(1, capacity);
    private readonly long lifetimeMs = (long)(entryLifetime ?? EntryLifetime).TotalMilliseconds;
    private readonly Func<DateTimeOffset>? customClock = clock;

    private long NowMs() => customClock != null ? customClock().ToUnixTimeMilliseconds() : Environment.TickCount64;

    public bool TryGet(string key, out string value)
    {
        lock (sync)
        {
            if (!entries.TryGetValue(key, out var entry))
            {
                value = "";
                return false;
            }
            if (NowMs() - entry.CreatedAtMs > lifetimeMs)
            {
                entries.Remove(key);
                order.Remove(entry.Node);
                value = "";
                return false;
            }
            if (!ReferenceEquals(entry.Node, order.First))
            {
                order.Remove(entry.Node);
                order.AddFirst(entry.Node);
            }
            value = entry.Value;
            return true;
        }
    }

    public void Set(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        lock (sync)
        {
            long now = NowMs();
            if (entries.TryGetValue(key, out var existing))
            {
                existing.Value = value;
                existing.CreatedAtMs = now;
                if (!ReferenceEquals(existing.Node, order.First))
                {
                    order.Remove(existing.Node);
                    order.AddFirst(existing.Node);
                }
                return;
            }

            entries[key] = new(value, now, order.AddFirst(key));
            while (entries.Count > maxEntries && order.Last is { } last)
            {
                order.RemoveLast();
                entries.Remove(last.Value);
            }
        }
    }

    private sealed class CacheEntry(string value, long createdAtMs, LinkedListNode<string> node)
    {
        public string Value { get; set; } = value;
        public long CreatedAtMs { get; set; } = createdAtMs;
        public LinkedListNode<string> Node { get; } = node;
    }
}
