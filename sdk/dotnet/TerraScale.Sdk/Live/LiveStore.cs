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

internal sealed class LiveSlot(string id, string hash, StoredDocument document)
{
    public string Id { get; } = id;

    public string Hash { get; set; } = hash;

    public StoredDocument Document { get; set; } = document;

    public object? Projected { get; set; }

    public string? ProjectedHash { get; set; }

    public long ProjectedStamp { get; set; }

    public long Epoch { get; set; }
}

internal sealed class LiveTouch(bool existed, string? hashBefore)
{
    public bool Existed { get; } = existed;

    public string? HashBefore { get; } = hashBefore;

    public bool Repositioned { get; set; }
}

internal sealed class LiveJournal(LiveStore store)
{
    private const int MaxTouched = 64;

    private readonly Dictionary<string, LiveTouch> _touched = new(StringComparer.Ordinal);

    public long Epoch { get; private set; } = 1;

    public bool Full { get; private set; } = true;

    public IReadOnlyList<LiveSlot> Order => store.Order;

    public IReadOnlyDictionary<string, LiveTouch> Touched => _touched;

    public bool Contains(string id) => store.Contains(id);

    public List<LiveRow<StoredDocument>> Rows() => store.Rows();

    public void Restart()
    {
        _touched.Clear();
        Full = false;
        Epoch++;
    }

    public void Overflow()
    {
        Full = true;
        _touched.Clear();
    }

    public LiveTouch? Touch(string id, LiveSlot? before)
    {
        if (Full)
        {
            return null;
        }
        if (_touched.TryGetValue(id, out var touch))
        {
            return touch;
        }
        if (_touched.Count >= MaxTouched)
        {
            Overflow();
            return null;
        }
        touch = new LiveTouch(before is not null, before?.Hash);
        _touched[id] = touch;
        return touch;
    }
}

internal sealed class LiveStore
{
    private readonly List<LiveSlot> _order = [];
    private readonly Dictionary<string, LiveSlot> _rows = new(StringComparer.Ordinal);
    private bool _resumable = true;

    public LiveStore() => Journal = new LiveJournal(this);

    public long? Total { get; private set; }

    public string? Digest { get; private set; }

    public bool HasData { get; private set; }

    public LiveJournal Journal { get; }

    public IReadOnlyList<LiveSlot> Order => _order;

    public bool Contains(string id) => _rows.ContainsKey(id);

    public LiveApplyOutcome Apply(LiveQueryFrame frame, bool verifyDigest, string queryName, out bool digestMatched)
    {
        digestMatched = true;
        var stagedOrder = frame.Reset ? new List<LiveSlot>(frame.Put.Count) : new List<LiveSlot>(_order);
        var stagedRows = frame.Reset
            ? new Dictionary<string, LiveSlot>(frame.Put.Count, StringComparer.Ordinal)
            : new Dictionary<string, LiveSlot>(_rows, StringComparer.Ordinal);
        foreach (var id in frame.Removed)
        {
            if (stagedRows.Remove(id, out var slot))
            {
                stagedOrder.Remove(slot);
            }
        }
        List<StoredDocument>? patchedDocs = frame.Changed.Count > 0 ? new List<StoredDocument>(frame.Changed.Count) : null;
        foreach (var change in frame.Changed)
        {
            if (!stagedRows.TryGetValue(change.Id, out var existing))
            {
                return Fail($"A change arrived for unknown row '{change.Id}'.");
            }
            if (LivePatcher.Apply(existing.Document, change.Patches) is not { } patched)
            {
                return Fail($"The field patches for row '{change.Id}' could not be applied.");
            }
            patchedDocs!.Add(patched);
            var updated = new LiveSlot(change.Id, change.Hash, patched);
            stagedRows[change.Id] = updated;
            var existingIndex = stagedOrder.IndexOf(existing);
            if (existingIndex >= 0)
            {
                stagedOrder[existingIndex] = updated;
            }
        }
        foreach (var row in frame.Put)
        {
            var id = row.Document.Id;
            var replacement = new LiveSlot(id, row.Hash, row.Document);
            if (stagedRows.TryGetValue(id, out var existing))
            {
                stagedRows[id] = replacement;
                var existingIndex = stagedOrder.IndexOf(existing);
                if (existingIndex >= 0)
                {
                    stagedOrder[existingIndex] = replacement;
                }
            }
            else
            {
                stagedOrder.Add(replacement);
                stagedRows[id] = replacement;
            }
        }
        foreach (var move in frame.Moved)
        {
            if (!stagedRows.TryGetValue(move.Id, out var slot))
            {
                return Fail($"A move arrived for unknown row '{move.Id}'.");
            }
            var index = stagedOrder.IndexOf(slot);
            stagedOrder.RemoveAt(index);
            if (move.AfterId is not { } afterId)
            {
                stagedOrder.Insert(0, slot);
                continue;
            }
            if (!stagedRows.TryGetValue(afterId, out var anchor) || ReferenceEquals(anchor, slot))
            {
                return Fail($"Row '{move.Id}' was moved after unknown row '{afterId}'.");
            }
            stagedOrder.Insert(stagedOrder.IndexOf(anchor) + 1, slot);
        }
        var nextTotal = frame.HasTotal ? frame.Total : (frame.Reset ? null : Total);
        if (frame.Digest is { } expectedDigest)
        {
            digestMatched = string.Equals(LiveWire.Digest(nextTotal, stagedOrder), expectedDigest, StringComparison.Ordinal);
            if (!frame.Reset && verifyDigest && !digestMatched)
            {
                return Fail($"The digest of live query '{queryName}' did not match after applying a delta.");
            }
        }
        if (frame.Reset)
        {
            _order.Clear();
            _rows.Clear();
            _resumable = true;
            Journal.Overflow();
        }
        foreach (var id in frame.Removed)
        {
            if (_rows.TryGetValue(id, out var slot))
            {
                Journal.Touch(id, slot);
                _rows.Remove(id);
                _order.Remove(slot);
            }
        }
        Dictionary<string, IReadOnlyList<LiveFieldPatch>>? patches = null;
        for (var i = 0; i < frame.Changed.Count; i++)
        {
            var change = frame.Changed[i];
            var existing = _rows[change.Id];
            Touch(existing);
            existing.Document = patchedDocs![i];
            existing.Hash = change.Hash;
            patches ??= new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal);
            patches[change.Id] = change.Patches;
        }
        foreach (var row in frame.Put)
        {
            var id = row.Document.Id;
            if (_rows.TryGetValue(id, out var existing))
            {
                Touch(existing);
                existing.Document = row.Document;
                existing.Hash = row.Hash;
            }
            else
            {
                var slot = new LiveSlot(id, row.Hash, row.Document);
                if (Journal.Touch(id, null) is { Existed: true } touch)
                {
                    touch.Repositioned = true;
                }
                slot.Epoch = Journal.Epoch;
                _order.Add(slot);
                _rows[id] = slot;
            }
            patches?.Remove(id);
        }
        foreach (var move in frame.Moved)
        {
            var slot = _rows[move.Id];
            var index = _order.IndexOf(slot);
            _order.RemoveAt(index);
            if (move.AfterId is not { } afterId)
            {
                Reposition(slot);
                _order.Insert(0, slot);
                continue;
            }
            var anchor = _rows[afterId];
            Reposition(slot);
            _order.Insert(_order.IndexOf(anchor) + 1, slot);
        }
        Total = nextTotal;
        if (frame.Digest is { } digest)
        {
            Digest = digest;
        }
        HasData = true;
        return patches is null ? LiveApplied.Empty : new LiveApplied(patches);
    }

    public bool Matches(string digest) => string.Equals(LiveWire.Digest(Total, _order), digest, StringComparison.Ordinal);

    public void Invalidate() => _resumable = false;

    public LiveResume? CaptureResume() => _resumable && HasData ? new LiveResume(Digest, Pairs()) : null;

    public List<LiveRow<StoredDocument>> Rows()
    {
        var rows = new List<LiveRow<StoredDocument>>(_order.Count);
        foreach (var slot in _order)
        {
            rows.Add(new LiveRow<StoredDocument>(slot.Id, slot.Hash, slot.Document));
        }
        return rows;
    }

    private void Touch(LiveSlot slot)
    {
        Journal.Touch(slot.Id, slot);
        slot.Epoch = Journal.Epoch;
    }

    private void Reposition(LiveSlot slot)
    {
        if (Journal.Touch(slot.Id, slot) is { } touch)
        {
            touch.Repositioned = true;
        }
        slot.Epoch = Journal.Epoch;
    }

    private List<KeyValuePair<string, string>> Pairs()
    {
        var pairs = new List<KeyValuePair<string, string>>(_order.Count);
        foreach (var slot in _order)
        {
            pairs.Add(new KeyValuePair<string, string>(slot.Id, slot.Hash));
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
