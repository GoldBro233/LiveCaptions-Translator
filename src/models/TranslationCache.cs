namespace LiveCaptionsTranslator.models
{
    public sealed class TranslationCache
    {
        public const int Capacity = 64;
        public static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(10);

        private readonly object sync = new();
        private readonly Dictionary<string, CacheEntry> entries = new(StringComparer.Ordinal);
        private readonly LinkedList<string> order = new();
        private readonly int capacity;
        private readonly TimeSpan entryLifetime;
        private readonly Func<DateTimeOffset> clock;

        public TranslationCache(
            int capacity = Capacity,
            TimeSpan? entryLifetime = null,
            Func<DateTimeOffset>? clock = null)
        {
            this.capacity = Math.Max(1, capacity);
            this.entryLifetime = entryLifetime ?? EntryLifetime;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public bool TryGet(string key, out string value)
        {
            lock (sync)
            {
                if (!entries.TryGetValue(key, out var entry))
                {
                    value = string.Empty;
                    return false;
                }

                if (clock() - entry.CreatedAt > entryLifetime)
                {
                    Remove(key, entry);
                    value = string.Empty;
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
                var now = clock();
                if (entries.TryGetValue(key, out var existing))
                {
                    existing.Value = value;
                    existing.CreatedAt = now;
                    order.Remove(existing.Node);
                    order.AddFirst(existing.Node);
                    return;
                }

                var node = order.AddFirst(key);
                entries[key] = new CacheEntry(value, now, node);
                while (entries.Count > capacity)
                {
                    var last = order.Last;
                    if (last == null)
                        break;
                    var lastKey = last.Value;
                    order.RemoveLast();
                    entries.Remove(lastKey);
                }
            }
        }

        private void Remove(string key, CacheEntry entry)
        {
            entries.Remove(key);
            order.Remove(entry.Node);
        }

        private sealed class CacheEntry
        {
            public string Value { get; set; }
            public DateTimeOffset CreatedAt { get; set; }
            public LinkedListNode<string> Node { get; }

            public CacheEntry(string value, DateTimeOffset createdAt, LinkedListNode<string> node)
            {
                Value = value;
                CreatedAt = createdAt;
                Node = node;
            }
        }
    }
}
