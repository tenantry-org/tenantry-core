using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Tenantry.EfCore.Internal;

/// <summary>
/// A cache of at most <paramref name="limit"/> values, which lets the ones used longest ago go when it is full. A read is
/// a dictionary lookup, without a lock.
/// </summary>
/// <param name="limit">The most values it keeps.</param>
/// <param name="create">Creates the value for a key. It may run more than once for a key, and one result is kept.</param>
internal sealed class RecentlyUsed<TValue>(int limit, Func<string, TValue> create)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _trimming = new();
    private long _clock;

    [SuppressMessage("Major Code Smell", "S2184", Justification = "The division is meant to round down.")]
    private readonly int _kept = limit - (limit / 10);

    public int Count => _entries.Count;

    public TValue Get(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = _entries.GetOrAdd(key, new Entry(create(key)));
            Trim(entry);
        }

        // A tick for each use orders the entries well enough, and costs no clock read.
        Volatile.Write(ref entry.LastUsed, Interlocked.Increment(ref _clock));
        return entry.Value;
    }

    // Lets a tenth go at a time, so a full cache does not sort its entries for every new key.
    private void Trim(Entry added)
    {
        if (_entries.Count <= limit)
        {
            return;
        }

        lock (_trimming)
        {
            var excess = _entries.Count <= limit ? 0 : _entries.Count - Math.Max(_kept, 1);

            foreach (var (key, entry) in _entries.ToArray()
                         .Where(pair => !ReferenceEquals(pair.Value, added))
                         .OrderBy(pair => Volatile.Read(ref pair.Value.LastUsed))
                         .Take(excess))
            {
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            }
        }
    }

    private sealed class Entry(TValue value)
    {
        public readonly TValue Value = value;

        public long LastUsed;
    }
}
