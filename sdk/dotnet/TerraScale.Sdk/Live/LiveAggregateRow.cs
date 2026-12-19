using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;

namespace TerraScale.Sdk;

internal sealed class LiveAggregateRow : IReadOnlyDictionary<string, JsonElement>
{
    private const byte EscapeByte = (byte)'\\';

    private readonly JsonElement _row;

    private Dictionary<string, JsonElement>? _materialized;

    private LiveAggregateRow(JsonElement row) => _row = row;

    public int Count => Materialized.Count;

    public IEnumerable<string> Keys => Materialized.Keys;

    public IEnumerable<JsonElement> Values => Materialized.Values;

    public JsonElement this[string key] =>
        TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");

    private Dictionary<string, JsonElement> Materialized
    {
        get
        {
            if (Volatile.Read(ref _materialized) is { } existing)
            {
                return existing;
            }
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in _row.EnumerateObject())
            {
                values[property.Name] = property.Value;
            }
            return Interlocked.CompareExchange(ref _materialized, values, null) ?? values;
        }
    }

    public static bool NamesValid(JsonElement rows)
    {
        var raw = JsonMarshal.GetRawUtf8Value(rows);
        return !raw.Contains(EscapeByte) && Utf8.IsValid(raw);
    }

    public static void ValidateNames(JsonElement row)
    {
        foreach (var property in row.EnumerateObject())
        {
            var name = JsonMarshal.GetRawUtf8PropertyName(property);
            if (name.Contains(EscapeByte) || !Utf8.IsValid(name))
            {
                _ = property.Name;
            }
        }
    }

    public static LiveAggregateRow FromOwned(JsonElement ownedRow) => new(ownedRow);

    public static LiveAggregateRow Create(JsonElement row, bool namesValid)
    {
        if (!namesValid)
        {
            ValidateNames(row);
        }
        return new LiveAggregateRow(row.Clone());
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, out JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Volatile.Read(ref _materialized) is { } materialized)
        {
            return materialized.TryGetValue(key, out value);
        }
        if (key.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return Materialized.TryGetValue(key, out value);
        }
        return _row.TryGetProperty(key, out value);
    }

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => Materialized.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class LiveAggregateRows : IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>
{
    private readonly JsonElement _array;
    private readonly int _count;
    private LiveAggregateRow? _first;
    private LiveAggregateRow[]? _rows;

    internal LiveAggregateRows(JsonElement ownedArray, int count)
    {
        _array = ownedArray;
        _count = count;
    }

    public int Count => _count;

    internal ReadOnlySpan<byte> RawUtf8 => JsonMarshal.GetRawUtf8Value(_array);

    public IReadOnlyDictionary<string, JsonElement> this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            if (Volatile.Read(ref _rows) is { } materialized)
            {
                return materialized[index];
            }
            if (index == 0)
            {
                return Volatile.Read(ref _first) ?? MaterializeFirst();
            }
            return MaterializeAll()[index];
        }
    }

    public IEnumerator<IReadOnlyDictionary<string, JsonElement>> GetEnumerator() =>
        ((IEnumerable<IReadOnlyDictionary<string, JsonElement>>)MaterializeAll()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private LiveAggregateRow MaterializeFirst()
    {
        using var enumerator = _array.EnumerateArray();
        enumerator.MoveNext();
        var created = LiveAggregateRow.FromOwned(enumerator.Current);
        return Interlocked.CompareExchange(ref _first, created, null) ?? created;
    }

    private LiveAggregateRow[] MaterializeAll()
    {
        if (Volatile.Read(ref _rows) is { } existing)
        {
            return existing;
        }
        var rows = new LiveAggregateRow[_count];
        var first = Volatile.Read(ref _first);
        var i = 0;
        foreach (var element in _array.EnumerateArray())
        {
            rows[i] = i == 0 && first is not null ? first : LiveAggregateRow.FromOwned(element);
            i++;
        }
        return Interlocked.CompareExchange(ref _rows, rows, null) ?? rows;
    }
}
