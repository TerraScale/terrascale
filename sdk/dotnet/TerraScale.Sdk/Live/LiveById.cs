using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace TerraScale.Sdk;

internal static class LiveProjectionStamp
{
    private static long s_last;

    public static long Next() => Interlocked.Increment(ref s_last);
}

internal sealed class LiveById<TRow>(LiveRow<TRow>[] rows, ImmutableDictionary<string, TRow> index)
    : IReadOnlyDictionary<string, TRow>, IDictionary<string, TRow>
{
    private LiveByIdKeys? _keys;
    private LiveByIdValues? _values;

    public int Count => rows.Length;

    public bool IsReadOnly => true;

    public TRow this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
        set => throw new NotSupportedException();
    }

    public IEnumerable<string> Keys => _keys ??= new LiveByIdKeys(rows, index);

    public IEnumerable<TRow> Values => _values ??= new LiveByIdValues(rows);

    ICollection<string> IDictionary<string, TRow>.Keys => _keys ??= new LiveByIdKeys(rows, index);

    ICollection<TRow> IDictionary<string, TRow>.Values => _values ??= new LiveByIdValues(rows);

    public bool ContainsKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return index.ContainsKey(key);
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TRow value)
    {
        ArgumentNullException.ThrowIfNull(key);
        return index.TryGetValue(key, out value);
    }

    public bool Contains(KeyValuePair<string, TRow> item) =>
        TryGetValue(item.Key, out var value) && EqualityComparer<TRow>.Default.Equals(value, item.Value);

    public void CopyTo(KeyValuePair<string, TRow>[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows.Length, array.Length - arrayIndex, nameof(array));
        for (var i = 0; i < rows.Length; i++)
        {
            array[arrayIndex + i] = new KeyValuePair<string, TRow>(rows[i].Id, rows[i].Row);
        }
    }

    public IEnumerator<KeyValuePair<string, TRow>> GetEnumerator()
    {
        for (var i = 0; i < rows.Length; i++)
        {
            yield return new KeyValuePair<string, TRow>(rows[i].Id, rows[i].Row);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Add(string key, TRow value) => throw new NotSupportedException();

    public void Add(KeyValuePair<string, TRow> item) => throw new NotSupportedException();

    public bool Remove(string key) => throw new NotSupportedException();

    public bool Remove(KeyValuePair<string, TRow> item) => throw new NotSupportedException();

    public void Clear() => throw new NotSupportedException();

    private sealed class LiveByIdKeys(LiveRow<TRow>[] rows, ImmutableDictionary<string, TRow> index)
        : ICollection<string>, IReadOnlyCollection<string>
    {
        public int Count => rows.Length;

        public bool IsReadOnly => true;

        public bool Contains(string item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return index.ContainsKey(item);
        }

        public void CopyTo(string[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(rows.Length, array.Length - arrayIndex, nameof(array));
            for (var i = 0; i < rows.Length; i++)
            {
                array[arrayIndex + i] = rows[i].Id;
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < rows.Length; i++)
            {
                yield return rows[i].Id;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(string item) => throw new NotSupportedException();

        public void Clear() => throw new NotSupportedException();

        public bool Remove(string item) => throw new NotSupportedException();
    }

    private sealed class LiveByIdValues(LiveRow<TRow>[] rows) : ICollection<TRow>, IReadOnlyCollection<TRow>
    {
        public int Count => rows.Length;

        public bool IsReadOnly => true;

        public bool Contains(TRow item)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (EqualityComparer<TRow>.Default.Equals(rows[i].Row, item))
                {
                    return true;
                }
            }
            return false;
        }

        public void CopyTo(TRow[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(rows.Length, array.Length - arrayIndex, nameof(array));
            for (var i = 0; i < rows.Length; i++)
            {
                array[arrayIndex + i] = rows[i].Row;
            }
        }

        public IEnumerator<TRow> GetEnumerator()
        {
            for (var i = 0; i < rows.Length; i++)
            {
                yield return rows[i].Row;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(TRow item) => throw new NotSupportedException();

        public void Clear() => throw new NotSupportedException();

        public bool Remove(TRow item) => throw new NotSupportedException();
    }
}
