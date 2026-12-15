using System.Text.Json;

namespace TerraScale.Apps;

public sealed class DocumentGroup
{
    internal DocumentGroup(JsonElement values) => Values = values;

    public JsonElement Values { get; }

    public string this[string name] => Values.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";

    public long Whole(string name) =>
        Values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.TryGetInt64(out var whole) ? whole : (long)value.GetDouble()
            : 0;

    public double? Number(string name) =>
        Values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

public sealed partial class Documents
{
    public long? Count { get; }
    public IReadOnlyList<DocumentGroup> Groups { get; }

    private static List<DocumentGroup> ReadGroups(JsonElement result)
    {
        var list = new List<DocumentGroup>();
        if (!result.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var item in groups.EnumerateArray())
        {
            list.Add(new DocumentGroup(item.Clone()));
        }
        return list;
    }
}

public sealed partial class DocumentQuery
{
    public const int MaxSearchChars = 512;
    public const int MaxGroupFields = 3;
    public const int MaxMetrics = 8;

    private bool _count;
    private string? _search;
    private string[]? _groupBy;
    private readonly List<(string As, string Function, string? Field)> _metrics = [];

    public DocumentQuery Count()
    {
        _count = true;
        return this;
    }

    public DocumentQuery Search(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxSearchChars)
        {
            throw new ArgumentException("Search for 1 to 512 characters.", nameof(text));
        }
        _search = text;
        return this;
    }

    public DocumentQuery GroupBy(params string[] fields)
    {
        if (fields is not { Length: > 0 and <= MaxGroupFields })
        {
            throw new ArgumentException("Group by 1 to 3 fields.", nameof(fields));
        }
        _groupBy = fields.ToArray();
        return this;
    }

    public DocumentQuery CountAs(string alias, string? field = null) => Metric(alias, "count", field);
    public DocumentQuery Sum(string alias, string field) => Metric(alias, "sum", field);
    public DocumentQuery Average(string alias, string field) => Metric(alias, "avg", field);
    public DocumentQuery Min(string alias, string field) => Metric(alias, "min", field);
    public DocumentQuery Max(string alias, string field) => Metric(alias, "max", field);

    private DocumentQuery Metric(string alias, string function, string? field)
    {
        if (_metrics.Count >= MaxMetrics)
        {
            throw new InvalidOperationException("Use at most 8 metrics per document query.");
        }
        _metrics.Add((alias, function, field));
        return this;
    }

    private void WriteComputed(Utf8JsonWriter writer)
    {
        if (_count)
        {
            writer.WriteBoolean("count", true);
        }
        if (_search is not null)
        {
            writer.WriteString("search", _search);
        }
        if (_groupBy is not null)
        {
            writer.WriteStartArray("groupBy");
            foreach (var field in _groupBy)
            {
                writer.WriteStringValue(field);
            }
            writer.WriteEndArray();
        }
        if (_groupBy is not null || _metrics.Count > 0)
        {
            writer.WriteStartArray("metrics");
            if (_metrics.Count == 0)
            {
                writer.WriteStartObject();
                writer.WriteString("as", "count");
                writer.WriteString("function", "count");
                writer.WriteEndObject();
            }
            foreach (var (alias, function, field) in _metrics)
            {
                writer.WriteStartObject();
                writer.WriteString("as", alias);
                writer.WriteString("function", function);
                if (field is not null)
                {
                    writer.WriteString("field", field);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }
}
