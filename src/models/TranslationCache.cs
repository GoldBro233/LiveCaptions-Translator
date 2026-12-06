namespace LiveCaptionsTranslator.models
{
    public sealed class TranslationCache(
        int capacity = TranslationCache.Capacity,
        TimeSpan? entryLifetime = null,
        Func<DateTimeOffset>? clock = null)
    {
        public const int Capacity = 64;
        public static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(10);

        private readonly object sync = new();
        private readonly Dictionary<string, CacheEntry> entries = new(StringComparer.Ordinal);
        private readonly LinkedList<string> order = new();
        private readonly int maxEntries = Math.Max(1, capacity);
        private readonly TimeSpan lifetime = entryLifetime ?? EntryLifetime;
        private readonly Func<DateTimeOffset> nowFunc = clock ?? (() => DateTimeOffset.UtcNow);

        public bool TryGet(string key, out string value)
        {
            lock (sync)
            {
                if (!entries.TryGetValue(key, out var entry))
                {
                    value = "";
                    return false;
                }
                if (nowFunc() - entry.CreatedAt > lifetime)
                {
                    entries.Remove(key);
                    order.Remove(entry.Node);
                    value = "";
                    return false;
                }
                order.Remove(entry.Node);
                order.AddFirst(entry.Node);
                value = entry.Value;
                return true;
            }
        }

        public void Set(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            lock (sync)
            {
                var now = nowFunc();
                if (entries.TryGetValue(key, out var existing))
                {
                    existing.Value = value;
                    existing.CreatedAt = now;
                    order.Remove(existing.Node);
                    order.AddFirst(existing.Node);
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

        private sealed class CacheEntry(string value, DateTimeOffset createdAt, LinkedListNode<string> node)
        {
            public string Value { get; set; } = value;
            public DateTimeOffset CreatedAt { get; set; } = createdAt;
            public LinkedListNode<string> Node { get; } = node;
        }
    }
}
