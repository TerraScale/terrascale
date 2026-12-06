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

    public static LiveAggregateRow Create(JsonElement row, bool namesValid)
    {
        if (namesValid)
        {
            return new LiveAggregateRow(row.Clone());
        }
        foreach (var property in row.EnumerateObject())
        {
            var name = JsonMarshal.GetRawUtf8PropertyName(property);
            if (name.Contains(EscapeByte) || !Utf8.IsValid(name))
            {
                _ = property.Name;
            }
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
