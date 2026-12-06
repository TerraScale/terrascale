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
    public static StoredDocument? Apply(StoredDocument document, IReadOnlyList<LiveFieldPatch> patches)
    {
        if (JsonSerializer.SerializeToNode(document, SdkJson.TypeInfo<StoredDocument>()) is not JsonObject root)
        {
            return null;
        }
        foreach (var patch in patches)
        {
            var applied = patch switch
            {
                LiveFieldSet set => Set(root, set.Path, set.Value),
                LiveFieldRemoved removed => Remove(root, removed.Path),
            };
            if (!applied)
            {
                return null;
            }
        }
        try
        {
            return root.Deserialize(SdkJson.TypeInfo<StoredDocument>()) is { } patched && string.Equals(patched.Id, document.Id, StringComparison.Ordinal)
                ? patched with { Data = patched.Data ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal) }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonNode? ToNode(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText());

    public static JsonElement ToElement(JsonNode? node) =>
        node is null ? LiveWire.NullElement : JsonSerializer.SerializeToElement(node, SdkJson.TypeInfo<JsonNode>());

    private static bool Set(JsonObject root, IReadOnlyList<string> path, JsonElement value)
    {
        JsonNode current = root;
        for (var i = 0; i < path.Count - 1; i++)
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

    private static bool Remove(JsonObject root, IReadOnlyList<string> path)
    {
        JsonNode current = root;
        for (var i = 0; i < path.Count - 1; i++)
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
}
