using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

internal readonly record struct LiveRow<TRow>(string Id, string Hash, TRow Row);

internal sealed record LiveApplied(IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> Patches)
{
    public static LiveApplied Empty { get; } = new(new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal));
}

internal readonly record struct LiveIntegrityFailed(string Message);

internal readonly union LiveApplyOutcome(LiveApplied, LiveIntegrityFailed);

internal sealed class LiveSlot
{
    private StoredDocument? _document;
    private LiveRawDocument? _raw;

    public LiveSlot(string id, string hash, StoredDocument document)
    {
        Id = id;
        Hash = hash;
        _document = document;
    }

    public LiveSlot(string id, string hash, LiveRawDocument raw)
    {
        Id = id;
        Hash = hash;
        _raw = raw;
    }

    public string Id { get; }

    public string Hash { get; set; }

    public LiveRawDocument? Raw => _raw;

    public StoredDocument Document
    {
        get => _document ?? (_document = _raw!.ToStoredDocument());
        set
        {
            _document = value;
            _raw = null;
        }
    }

    public object? Projected { get; set; }

    public string? ProjectedHash { get; set; }

    public long ProjectedStamp { get; set; }

    public long Epoch { get; set; }

    public int Index { get; set; } = -1;

    public void SetRaw(LiveRawDocument raw)
    {
        _raw = raw;
        _document = null;
    }

    public void ClearCachedDocument() => _document = null;
}

internal sealed class LiveStore
{
    private enum UndoKind : byte
    {
        Removed,
        Mutated,
        MutatedRaw,
        Added,
        Moved,
    }

    private readonly record struct UndoEntry(
        UndoKind Kind,
        LiveSlot Slot,
        int Index,
        StoredDocument? PreviousDocument,
        LiveRawDocument? PreviousRaw,
        string? PreviousHash);

    private readonly List<UndoEntry> _undo = [];
    private List<LiveSlot> _order = [];
    private Dictionary<string, LiveSlot> _rows = new(StringComparer.Ordinal);
    private bool _resumable = true;

    public LiveStore() => Journal = new LiveJournal(this);

    public long? Total { get; private set; }

    public string? Digest { get; private set; }

    public bool HasData { get; private set; }

    public LiveJournal Journal { get; }

    public IReadOnlyList<LiveSlot> Order => _order;

    public bool Contains(string id) => _rows.ContainsKey(id);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public LiveApplyOutcome Apply(LiveQueryFrame frame, bool verifyDigest, string queryName, out bool digestMatched)
    {
        digestMatched = true;
        List<LiveSlot>? previousOrder = null;
        Dictionary<string, LiveSlot>? previousRows = null;
        var reset = frame.Reset;
        var canUndo = !reset && ((verifyDigest && frame.Digest is not null) || frame.Changed.Count > 1 || frame.Moved.Count > 0);
        if (reset)
        {
            previousOrder = _order;
            previousRows = _rows;
            _order = new List<LiveSlot>(frame.Put.Count);
            _rows = new Dictionary<string, LiveSlot>(frame.Put.Count, StringComparer.Ordinal);
            _resumable = true;
        }
        else if (_undo.Count > 0)
        {
            _undo.Clear();
        }
        var removed = frame.Removed;
        for (var i = 0; i < removed.Count; i++)
        {
            var id = removed[i];
            if (_rows.Remove(id, out var slot))
            {
                var index = IndexOf(slot);
                if (!reset)
                {
                    Journal.Touch(id, slot);
                    if (canUndo)
                    {
                        _undo.Add(new UndoEntry(UndoKind.Removed, slot, index, null, null, null));
                    }
                }
                RemoveAt(index);
            }
        }
        Dictionary<string, IReadOnlyList<LiveFieldPatch>>? patches = null;
        var changed = frame.Changed;
        if (changed.Count > 0)
        {
            var frameSpan = frame.FrameData.Span;
            for (var i = 0; i < changed.Count; i++)
            {
                var change = changed[i];
                if (!_rows.TryGetValue(change.Id, out var existing))
                {
                    return Rollback(reset, previousOrder, previousRows, $"A change arrived for unknown row '{change.Id}'.");
                }
                if (change.RawPatches is { Length: > 0 } rawPatches && existing.Raw is { } existingRaw)
                {
                    var backup = canUndo ? existingRaw.Clone() : null;
                    if (existingRaw.TryApply(frameSpan, rawPatches, out var needsFallback))
                    {
                        if (!reset)
                        {
                            Touch(existing);
                            if (canUndo)
                            {
                                _undo.Add(new UndoEntry(UndoKind.MutatedRaw, existing, -1, null, backup, existing.Hash));
                            }
                        }
                        existing.ClearCachedDocument();
                        existing.Hash = change.Hash;
                        if (change.Patches.Count > 0)
                        {
                            patches ??= new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal);
                            patches[change.Id] = change.Patches;
                        }
                        continue;
                    }
                    if (!needsFallback)
                    {
                        if (backup is not null)
                        {
                            existing.SetRaw(backup);
                        }
                        return Rollback(reset, previousOrder, previousRows, $"The field patches for row '{change.Id}' could not be applied.");
                    }
                    if (backup is not null)
                    {
                        existing.SetRaw(backup);
                    }
                }
                if (LivePatcher.Apply(existing.Document, change.Patches) is not { } patched)
                {
                    return Rollback(reset, previousOrder, previousRows, $"The field patches for row '{change.Id}' could not be applied.");
                }
                if (!reset)
                {
                    Touch(existing);
                    if (canUndo)
                    {
                        _undo.Add(new UndoEntry(UndoKind.Mutated, existing, -1, existing.Document, null, existing.Hash));
                    }
                }
                existing.Document = patched;
                existing.Hash = change.Hash;
                if (change.Patches.Count > 0)
                {
                    patches ??= new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(StringComparer.Ordinal);
                    patches[change.Id] = change.Patches;
                }
            }
        }
        var put = frame.Put;
        for (var i = 0; i < put.Count; i++)
        {
            var row = put[i];
            var id = row.Raw.Id;
            if (_rows.TryGetValue(id, out var existing))
            {
                if (!reset)
                {
                    Touch(existing);
                    if (canUndo)
                    {
                        if (existing.Raw is { } prevRaw)
                        {
                            _undo.Add(new UndoEntry(UndoKind.MutatedRaw, existing, -1, null, prevRaw, existing.Hash));
                        }
                        else
                        {
                            _undo.Add(new UndoEntry(UndoKind.Mutated, existing, -1, existing.Document, null, existing.Hash));
                        }
                    }
                }
                existing.SetRaw(row.Raw);
                existing.Hash = row.Hash;
            }
            else
            {
                var slot = new LiveSlot(id, row.Hash, row.Raw) { Index = _order.Count };
                if (!reset)
                {
                    if (Journal.Touch(id, null) is { } touch)
                    {
                        touch.Slot = slot;
                        if (touch.Existed)
                        {
                            touch.Repositioned = true;
                        }
                    }
                    slot.Epoch = Journal.Epoch;
                    if (canUndo)
                    {
                        _undo.Add(new UndoEntry(UndoKind.Added, slot, slot.Index, null, null, null));
                    }
                }
                _order.Add(slot);
                _rows[id] = slot;
            }
            patches?.Remove(id);
        }
        var moved = frame.Moved;
        for (var i = 0; i < moved.Count; i++)
        {
            var move = moved[i];
            if (!_rows.TryGetValue(move.Id, out var slot))
            {
                return Rollback(reset, previousOrder, previousRows, $"A move arrived for unknown row '{move.Id}'.");
            }
            var fromIndex = IndexOf(slot);
            int toIndex;
            if (move.AfterId is not { } afterId)
            {
                toIndex = 0;
            }
            else
            {
                if (!_rows.TryGetValue(afterId, out var anchor) || ReferenceEquals(anchor, slot))
                {
                    return Rollback(reset, previousOrder, previousRows, $"Row '{move.Id}' was moved after unknown row '{afterId}'.");
                }
                var anchorIndex = IndexOf(anchor);
                toIndex = anchorIndex < fromIndex ? anchorIndex + 1 : anchorIndex;
            }
            if (!reset)
            {
                Reposition(slot);
            }
            if (fromIndex != toIndex)
            {
                MoveSlot(fromIndex, toIndex);
                if (!reset && canUndo)
                {
                    _undo.Add(new UndoEntry(UndoKind.Moved, slot, fromIndex, null, null, null));
                }
            }
        }
        var nextTotal = frame.HasTotal ? frame.Total : (reset ? null : Total);
        if (frame.Digest is { } expectedDigest)
        {
            digestMatched = string.Equals(LiveWire.Digest(nextTotal, _order), expectedDigest, StringComparison.Ordinal);
            if (!reset && verifyDigest && !digestMatched)
            {
                return Rollback(reset, previousOrder, previousRows, $"The digest of live query '{queryName}' did not match after applying a delta.");
            }
        }
        if (reset)
        {
            Journal.Overflow();
        }
        else if (_undo.Count > 0)
        {
            _undo.Clear();
        }
        Total = nextTotal;
        if (frame.Digest is { } digest)
        {
            Digest = digest;
        }
        HasData = true;
        return patches is null ? LiveApplied.Empty : new LiveApplied(patches);
    }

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

    private int IndexOf(LiveSlot slot)
    {
        var index = slot.Index;
        if ((uint)index < (uint)_order.Count && ReferenceEquals(_order[index], slot))
        {
            return index;
        }
        index = _order.IndexOf(slot);
        slot.Index = index;
        return index;
    }

    private void RemoveAt(int index)
    {
        var removed = _order[index];
        removed.Index = -1;
        _order.RemoveAt(index);
        var span = CollectionsMarshal.AsSpan(_order);
        for (var i = index; i < span.Length; i++)
        {
            span[i].Index = i;
        }
    }

    private void InsertAt(int index, LiveSlot slot)
    {
        _order.Insert(index, slot);
        var span = CollectionsMarshal.AsSpan(_order);
        for (var i = index; i < span.Length; i++)
        {
            span[i].Index = i;
        }
    }

    private void MoveSlot(int from, int to)
    {
        var span = CollectionsMarshal.AsSpan(_order);
        var slot = span[from];
        if (from < to)
        {
            for (var i = from; i < to; i++)
            {
                var moved = span[i + 1];
                moved.Index = i;
                span[i] = moved;
            }
        }
        else
        {
            for (var i = from; i > to; i--)
            {
                var moved = span[i - 1];
                moved.Index = i;
                span[i] = moved;
            }
        }
        slot.Index = to;
        span[to] = slot;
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

    private LiveIntegrityFailed Rollback(
        bool reset,
        List<LiveSlot>? previousOrder,
        Dictionary<string, LiveSlot>? previousRows,
        string message)
    {
        if (reset)
        {
            _order = previousOrder!;
            _rows = previousRows!;
        }
        else
        {
            for (var i = _undo.Count - 1; i >= 0; i--)
            {
                var entry = _undo[i];
                switch (entry.Kind)
                {
                    case UndoKind.Removed:
                        _rows[entry.Slot.Id] = entry.Slot;
                        InsertAt(entry.Index, entry.Slot);
                        break;
                    case UndoKind.Mutated:
                        entry.Slot.Document = entry.PreviousDocument!;
                        entry.Slot.Hash = entry.PreviousHash!;
                        break;
                    case UndoKind.MutatedRaw:
                        entry.Slot.SetRaw(entry.PreviousRaw!);
                        entry.Slot.Hash = entry.PreviousHash!;
                        break;
                    case UndoKind.Added:
                        _rows.Remove(entry.Slot.Id);
                        RemoveAt(entry.Index);
                        break;
                    case UndoKind.Moved:
                        MoveSlot(IndexOf(entry.Slot), entry.Index);
                        break;
                }
            }
            _undo.Clear();
            Journal.Overflow();
        }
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
