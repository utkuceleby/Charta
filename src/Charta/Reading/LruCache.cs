using System.Diagnostics.CodeAnalysis;

namespace Charta.Reading;

/// <summary>
/// A least-recently-used cache bounded by the total size of its values, not by their count. A hit
/// (<see cref="TryGet"/>) makes the entry the most recent one; <see cref="Add"/> evicts the least recently used entries
/// until the new one fits.
/// </summary>
internal sealed class LruCache<TKey, TValue>(long capacity, IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map = new(comparer);
    private readonly LinkedList<Entry> _order = new(); // first = most recently used

    /// <summary>The sum of the sizes of the cached values.</summary>
    public long TotalSize { get; private set; }

    /// <summary>The cached value for <paramref name="key"/>, which becomes the most recently used entry.</summary>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (_map.TryGetValue(key, out var node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
            value = node.Value.Value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Caches <paramref name="value"/> as the most recently used entry (replacing an earlier one for the same key),
    /// after evicting the least recently used entries until it fits. A value larger than the capacity itself is kept
    /// alone; callers that must not hold such a value check its size first.
    /// </summary>
    public void Add(TKey key, TValue value, long size)
    {
        Remove(key);
        while (_order.Last is { } oldest && TotalSize + size > capacity)
        {
            Remove(oldest.Value.Key);
        }

        _map[key] = _order.AddFirst(new Entry(key, value, size));
        TotalSize += size;
    }

    /// <summary>Drops the entry for <paramref name="key"/>, if there is one.</summary>
    public void Remove(TKey key)
    {
        if (_map.Remove(key, out var node))
        {
            _order.Remove(node);
            TotalSize -= node.Value.Size;
        }
    }

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
        TotalSize = 0;
    }

    private readonly record struct Entry(TKey Key, TValue Value, long Size);
}
