using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

internal readonly record struct LiveRow<TRow>(string Id, string Hash, TRow Row);

internal sealed record LiveApplied(IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> Patches)
{
    public static LiveApplied Empty { get; } = new(new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal));
}

internal readonly record struct LiveIntegrityFailed(string Message);

internal readonly union LiveApplyOutcome(LiveApplied, LiveIntegrityFailed);

internal sealed class LiveStore
{
    private readonly List<string> _order = [];
    private readonly Dictionary<string, LiveWireRow> _rows = new(StringComparer.Ordinal);
    private bool _resumable = true;

    public long? Total { get; private set; }

    public string? Digest { get; private set; }

    public bool HasData { get; private set; }

    public LiveApplyOutcome Apply(LiveQueryFrame frame)
    {
        if (frame.Reset)
        {
            _order.Clear();
            _rows.Clear();
            _resumable = true;
        }
        foreach (var id in frame.Removed)
        {
            if (_rows.Remove(id))
            {
                _order.Remove(id);
            }
        }
        Dictionary<string, IReadOnlyList<LiveFieldPatch>>? patches = null;
        foreach (var change in frame.Changed)
        {
            if (!_rows.TryGetValue(change.Id, out var existing))
            {
                return Fail($"A change arrived for unknown row '{change.Id}'.");
            }
            if (LivePatcher.Apply(existing.Document, change.Patches) is not { } patched)
            {
                return Fail($"The field patches for row '{change.Id}' could not be applied.");
            }
            _rows[change.Id] = new LiveWireRow(patched, change.Hash);
            patches ??= new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal);
            patches[change.Id] = change.Patches;
        }
        foreach (var row in frame.Put)
        {
            var id = row.Document.Id;
            if (!_rows.ContainsKey(id))
            {
                _order.Add(id);
            }
            _rows[id] = row;
            patches?.Remove(id);
        }
        foreach (var move in frame.Moved)
        {
            var index = _order.IndexOf(move.Id);
            if (index < 0)
            {
                return Fail($"A move arrived for unknown row '{move.Id}'.");
            }
            _order.RemoveAt(index);
            if (move.AfterId is not { } afterId)
            {
                _order.Insert(0, move.Id);
                continue;
            }
            var after = _order.IndexOf(afterId);
            if (after < 0)
            {
                return Fail($"Row '{move.Id}' was moved after unknown row '{afterId}'.");
            }
            _order.Insert(after + 1, move.Id);
        }
        if (frame.HasTotal)
        {
            Total = frame.Total;
        }
        else if (frame.Reset)
        {
            Total = null;
        }
        if (frame.Digest is { } digest)
        {
            Digest = digest;
        }
        HasData = true;
        return patches is null ? LiveApplied.Empty : new LiveApplied(patches);
    }

    public bool Matches(string digest) => string.Equals(LiveWire.Digest(Total, Pairs()), digest, StringComparison.Ordinal);

    public void Invalidate() => _resumable = false;

    public LiveResume? CaptureResume() => _resumable && HasData ? new LiveResume(Digest, Pairs()) : null;

    public List<LiveRow<StoredDocument>> Rows()
    {
        var rows = new List<LiveRow<StoredDocument>>(_order.Count);
        foreach (var id in _order)
        {
            var row = _rows[id];
            rows.Add(new LiveRow<StoredDocument>(id, row.Hash, row.Document));
        }
        return rows;
    }

    private List<KeyValuePair<string, string>> Pairs()
    {
        var pairs = new List<KeyValuePair<string, string>>(_order.Count);
        foreach (var id in _order)
        {
            pairs.Add(new KeyValuePair<string, string>(id, _rows[id].Hash));
        }
        return pairs;
    }

    private LiveIntegrityFailed Fail(string message)
    {
        _resumable = false;
        return new LiveIntegrityFailed(message);
    }
}

internal static class LivePatcher
{
    private const string IdMember = "id";

    private const string DataMember = "data";

    private const string CreatedAtMember = "createdAt";

    private const string UpdatedAtMember = "updatedAt";

    public static StoredDocument? Apply(StoredDocument document, IReadOnlyList<LiveFieldPatch> patches)
    {
        if (patches.Count == 0)
        {
            return document;
        }
        var state = new PatchState(document);
        foreach (var patch in patches)
        {
            var applied = patch switch
            {
                LiveFieldSet set => state.Set(set.Path, set.Value),
                LiveFieldRemoved removed => state.Remove(removed.Path),
            };
            if (!applied)
            {
                return null;
            }
        }
        return state.Complete();
    }

    public static JsonNode? ToNode(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Object => JsonObject.Create(value),
        JsonValueKind.Array => JsonArray.Create(value),
        _ => JsonValue.Create(value),
    };

    public static JsonElement ToElement(JsonNode? node) =>
        node is null ? LiveWire.NullElement : LiveJson.Write(node, static (writer, value) => value.WriteTo(writer));

    private static bool Set(JsonObject root, IReadOnlyList<string> path, int start, JsonElement value)
    {
        JsonNode current = root;
        for (var i = start; i < path.Count - 1; i++)
        {
            if (Child(current, path[i]) is { } next)
            {
                current = next;
                continue;
            }
            if (current is not JsonObject parent)
            {
                return false;
            }
            var created = new JsonObject();
            parent[path[i]] = created;
            current = created;
        }
        var leaf = path[^1];
        if (current is JsonObject target)
        {
            target[leaf] = ToNode(value);
            return true;
        }
        if (current is JsonArray array && Index(leaf) is { } index && index <= array.Count)
        {
            if (index == array.Count)
            {
                array.Add(ToNode(value));
            }
            else
            {
                array[index] = ToNode(value);
            }
            return true;
        }
        return false;
    }

    private static bool Remove(JsonObject root, IReadOnlyList<string> path, int start)
    {
        JsonNode current = root;
        for (var i = start; i < path.Count - 1; i++)
        {
            if (Child(current, path[i]) is not { } next)
            {
                return true;
            }
            current = next;
        }
        var leaf = path[^1];
        if (current is JsonObject target)
        {
            target.Remove(leaf);
            return true;
        }
        if (current is JsonArray array && Index(leaf) is { } index)
        {
            if (index < array.Count)
            {
                array.RemoveAt(index);
            }
            return true;
        }
        return false;
    }

    private static JsonNode? Child(JsonNode node, string segment)
    {
        if (node is JsonObject obj)
        {
            return obj.TryGetPropertyValue(segment, out var value) ? value : null;
        }
        return node is JsonArray array && Index(segment) is { } index && index < array.Count ? array[index] : null;
    }

    private static int? Index(string segment) =>
        int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;

    private static bool IsReserved(string member) =>
        string.Equals(member, IdMember, StringComparison.Ordinal)
        || string.Equals(member, CreatedAtMember, StringComparison.Ordinal)
        || string.Equals(member, UpdatedAtMember, StringComparison.Ordinal);

    private struct PatchState
    {
        private readonly StoredDocument _source;
        private Dictionary<string, JsonElement>? _data;
        private Dictionary<string, JsonObject>? _fields;
        private DateTimeOffset _createdAt;
        private DateTimeOffset _updatedAt;
        private bool _datesChanged;

        public PatchState(StoredDocument source)
        {
            _source = source;
            _createdAt = source.CreatedAt;
            _updatedAt = source.UpdatedAt;
        }

        public bool Set(IReadOnlyList<string> path, JsonElement value)
        {
            if (path.Count == 0)
            {
                return false;
            }
            var head = path[0];
            if (string.Equals(head, DataMember, StringComparison.Ordinal))
            {
                if (path.Count == 1)
                {
                    return ReplaceData(value);
                }
                var field = path[1];
                if (path.Count == 2)
                {
                    Data()[field] = value;
                    _fields?.Remove(field);
                    return true;
                }
                return LivePatcher.Set(Field(field), path, 1, value);
            }
            if (path.Count > 1)
            {
                return !IsReserved(head);
            }
            if (string.Equals(head, IdMember, StringComparison.Ordinal))
            {
                return value.ValueKind == JsonValueKind.String && value.ValueEquals(_source.Id);
            }
            if (string.Equals(head, CreatedAtMember, StringComparison.Ordinal))
            {
                _datesChanged = true;
                return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _createdAt);
            }
            if (string.Equals(head, UpdatedAtMember, StringComparison.Ordinal))
            {
                _datesChanged = true;
                return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _updatedAt);
            }
            return true;
        }

        public bool Remove(IReadOnlyList<string> path)
        {
            if (path.Count == 0)
            {
                return false;
            }
            var head = path[0];
            if (string.Equals(head, DataMember, StringComparison.Ordinal))
            {
                if (path.Count == 1)
                {
                    _data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    _fields?.Clear();
                    return true;
                }
                var field = path[1];
                if (path.Count == 2)
                {
                    Data().Remove(field);
                    _fields?.Remove(field);
                    return true;
                }
                if (_fields is null || !_fields.ContainsKey(field))
                {
                    var current = _data ?? _source.Data;
                    if (!current.TryGetValue(field, out var existing) || existing.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        return true;
                    }
                }
                return LivePatcher.Remove(Field(field), path, 1);
            }
            if (string.Equals(head, IdMember, StringComparison.Ordinal))
            {
                return false;
            }
            if (path.Count > 1)
            {
                return !IsReserved(head);
            }
            if (string.Equals(head, CreatedAtMember, StringComparison.Ordinal))
            {
                _datesChanged = true;
                _createdAt = default;
            }
            else if (string.Equals(head, UpdatedAtMember, StringComparison.Ordinal))
            {
                _datesChanged = true;
                _updatedAt = default;
            }
            return true;
        }

        public readonly StoredDocument Complete()
        {
            var data = _data;
            if (_fields is { Count: > 0 } fields)
            {
                data ??= new Dictionary<string, JsonElement>(_source.Data, StringComparer.Ordinal);
                foreach (var (field, holder) in fields)
                {
                    if (holder.TryGetPropertyValue(field, out var node))
                    {
                        data[field] = ToElement(node);
                    }
                    else
                    {
                        data.Remove(field);
                    }
                }
            }
            if (data is null && !_datesChanged)
            {
                return _source;
            }
            return _source with
            {
                CreatedAt = _createdAt,
                UpdatedAt = _updatedAt,
                Data = data ?? _source.Data,
            };
        }

        private Dictionary<string, JsonElement> Data() =>
            _data ??= new Dictionary<string, JsonElement>(_source.Data, StringComparer.Ordinal);

        private JsonObject Field(string field)
        {
            _fields ??= new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            if (_fields.TryGetValue(field, out var holder))
            {
                return holder;
            }
            holder = [];
            var current = _data ?? _source.Data;
            if (current.TryGetValue(field, out var existing))
            {
                holder[field] = ToNode(existing);
            }
            _fields[field] = holder;
            return holder;
        }

        private bool ReplaceData(JsonElement value)
        {
            if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            {
                return false;
            }
            var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    data[property.Name] = property.Value;
                }
            }
            _data = data;
            _fields?.Clear();
            return true;
        }
    }
}
