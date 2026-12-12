using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale.Apps;

public sealed class Row
{
    internal readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);

    internal Row(string id) => Id = id;

    public string Id { get; }
    public string this[string key] => Values.GetValueOrDefault(key, "");

    public int Number(string key, int fallback = 0) =>
        int.TryParse(this[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
}

public sealed class StateTable
{
    private readonly List<Row> _rows = [];
    private int _next = 1;
    private bool _changed;

    internal StateTable(string json)
    {
        if (json.Length == 0)
        {
            return;
        }

        using var document = JsonDocument.Parse(json);
        _next = document.RootElement.GetProperty("next").GetInt32();
        foreach (var entry in document.RootElement.GetProperty("rows").EnumerateObject())
        {
            var row = new Row(entry.Name);
            foreach (var field in entry.Value.EnumerateObject())
            {
                row.Values.Add(field.Name, field.Value.GetString() ?? "");
            }
            _rows.Add(row);
        }
    }

    public IReadOnlyList<Row> Rows => _rows;
    public Row? Find(string id) => _rows.Find(item => item.Id == id);

    public Row Add(params (string Key, string Value)[] fields)
    {
        var row = new Row((_next++).ToString(CultureInfo.InvariantCulture));
        _rows.Add(row);
        _changed = true;
        Apply(row, fields);
        return row;
    }

    public bool Update(Row row, params (string Key, string Value)[] fields)
    {
        if (!_rows.Contains(row))
        {
            return false;
        }
        Apply(row, fields);
        return true;
    }

    public bool Delete(Row row)
    {
        if (!_rows.Remove(row))
        {
            return false;
        }
        _changed = true;
        return true;
    }

    private void Apply(Row row, (string Key, string Value)[] fields)
    {
        foreach (var (key, value) in fields)
        {
            if (!row.Values.TryGetValue(key, out var previous) || previous != value)
            {
                row.Values[key] = value;
                _changed = true;
            }
        }
    }

    internal void Save(Request request, string key)
    {
        if (!_changed)
        {
            return;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("next", _next);
        writer.WriteStartObject("rows");
        foreach (var row in _rows)
        {
            writer.WriteStartObject(row.Id);
            foreach (var (name, value) in row.Values)
            {
                writer.WriteString(name, value);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        request.Set(key, Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
