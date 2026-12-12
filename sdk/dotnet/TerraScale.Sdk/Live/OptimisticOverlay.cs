using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale.Sdk;

internal sealed record OptimisticInsert(StoredDocument Document);

internal sealed record OptimisticUpdate(
    IReadOnlyDictionary<string, JsonElement> Set,
    IReadOnlyList<string> Unset,
    IReadOnlyList<LiveFieldPatch> Patches);

internal sealed record OptimisticDelete(string Id);

internal readonly union OptimisticChange(OptimisticInsert, OptimisticUpdate, OptimisticDelete);

internal sealed record LiveWriteAccepted(StoredDocument? Document, CausalBookmark? Bookmark);

internal readonly union LiveWriteOutcome(LiveWriteAccepted, ApiFailure) : ISdkOutcome<LiveWriteOutcome>
{
    static LiveWriteOutcome ISdkOutcome<LiveWriteOutcome>.FromFailure(ApiFailure failure) => failure;
}

internal sealed class PendingMutation(long key, string id, OptimisticChange change)
{
    public long Key { get; } = key;

    public string Id { get; } = id;

    public OptimisticChange Change { get; } = change;

    public bool Accepted { get; private set; }

    public CausalBookmark? Bookmark { get; private set; }

    public StoredDocument? ServerDocument { get; private set; }

    public int Revision { get; private set; }

    public TaskCompletionSource<bool> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Tag => $"~{Key}.{Revision}";

    public void Accept(LiveWriteAccepted accepted)
    {
        Accepted = true;
        Bookmark = accepted.Bookmark;
        ServerDocument = accepted.Document;
        Revision++;
    }

    public bool IsCoveredBy(LiveWatermark? watermark) =>
        Accepted && (Bookmark is not { } bookmark || (watermark is { } observed && observed.Covers(bookmark)));
}

internal sealed class OptimisticOverlay
{
    private readonly List<PendingMutation> _pending = [];
    private long _nextKey;

    public bool IsEmpty => _pending.Count == 0;

    public PendingMutation Add(string id, OptimisticChange change)
    {
        var pending = new PendingMutation(++_nextKey, id, change);
        _pending.Add(pending);
        return pending;
    }

    public bool Remove(PendingMutation pending) => _pending.Remove(pending);

    public bool Accept(PendingMutation pending, LiveWriteAccepted accepted, LiveWatermark? position)
    {
        if (!_pending.Contains(pending))
        {
            return false;
        }
        pending.Accept(accepted);
        return accepted.Bookmark is not null && position is not null && pending.IsCoveredBy(position) && _pending.Remove(pending);
    }

    public bool DropCovered(LiveWatermark position)
    {
        var dropped = false;
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            if (_pending[i].IsCoveredBy(position))
            {
                _pending.RemoveAt(i);
                dropped = true;
            }
        }
        return dropped;
    }

    public List<PendingMutation> TakeAll()
    {
        var all = new List<PendingMutation>(_pending);
        _pending.Clear();
        return all;
    }

    public IReadOnlyList<LiveRow<StoredDocument>> Apply(
        List<LiveRow<StoredDocument>> confirmed,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches,
        out IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> merged)
    {
        merged = patches;
        if (_pending.Count == 0)
        {
            return confirmed;
        }
        Dictionary<string, IReadOnlyList<LiveFieldPatch>>? extra = null;
        foreach (var pending in _pending)
        {
            var index = confirmed.FindIndex(row => string.Equals(row.Id, pending.Id, StringComparison.Ordinal));
            var overlaid = pending.Change switch
            {
                OptimisticInsert insert => Insert(confirmed, index, pending, insert),
                OptimisticUpdate update => Update(confirmed, index, pending, update),
                OptimisticDelete => Delete(confirmed, index),
            };
            if (overlaid is { } patched)
            {
                extra ??= new Dictionary<string, IReadOnlyList<LiveFieldPatch>>(patches, StringComparer.Ordinal);
                extra[pending.Id] = extra.TryGetValue(pending.Id, out var existing) ? [.. existing, .. patched] : patched;
            }
        }
        if (extra is not null)
        {
            merged = extra;
        }
        return confirmed;
    }

    private static IReadOnlyList<LiveFieldPatch>? Insert(
        List<LiveRow<StoredDocument>> rows,
        int index,
        PendingMutation pending,
        OptimisticInsert insert)
    {
        var row = new LiveRow<StoredDocument>(pending.Id, pending.Tag, pending.ServerDocument ?? insert.Document);
        if (index >= 0)
        {
            rows[index] = row;
        }
        else
        {
            rows.Insert(0, row);
        }
        return null;
    }

    private static IReadOnlyList<LiveFieldPatch>? Update(
        List<LiveRow<StoredDocument>> rows,
        int index,
        PendingMutation pending,
        OptimisticUpdate update)
    {
        if (index < 0)
        {
            return null;
        }
        var current = rows[index];
        var document = pending.ServerDocument ?? Merge(current.Row, update);
        rows[index] = new LiveRow<StoredDocument>(pending.Id, current.Hash + pending.Tag, document);
        return update.Patches;
    }

    private static IReadOnlyList<LiveFieldPatch>? Delete(List<LiveRow<StoredDocument>> rows, int index)
    {
        if (index >= 0)
        {
            rows.RemoveAt(index);
        }
        return null;
    }

    private static StoredDocument Merge(StoredDocument document, OptimisticUpdate update)
    {
        var data = new Dictionary<string, JsonElement>(document.Data, StringComparer.Ordinal);
        foreach (var (name, value) in update.Set)
        {
            data[name] = value;
        }
        foreach (var name in update.Unset)
        {
            data.Remove(name);
        }
        return document with { Data = data };
    }
}

internal sealed partial class LiveRowsCore
{
    private const string IdProperty = "id";

    private const string DataSegment = "data";

    public Task<LiveMutationOutcome> InsertAsync(JsonElement document, CancellationToken cancellationToken)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The document must be a JSON object.", nameof(document));
        }
        var now = Session.TimeProvider.GetUtcNow();
        string? id = null;
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.EnumerateObject())
        {
            if (property.NameEquals(IdProperty))
            {
                id = property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } given ? given : null;
                continue;
            }
            data[property.Name] = property.Value;
        }
        var resolved = id ?? LiveUlid.New(now);
        var content = SdkTransport.WriteJson(writer => WriteInsert(writer, resolved, document));
        return MutateAsync(
            resolved,
            new OptimisticInsert(new StoredDocument(resolved, now, now, data)),
            HttpMethod.Post,
            _collection.DocumentsPath,
            content,
            cancellationToken);
    }

    public Task<LiveMutationOutcome> UpdateAsync(string id, JsonElement changes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (changes.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The changes must be a JSON object.", nameof(changes));
        }
        var set = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var unset = new List<string>();
        var patches = new List<LiveFieldPatch>();
        foreach (var property in changes.EnumerateObject())
        {
            if (property.NameEquals(DocumentPatch.UnsetKey) && property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in property.Value.EnumerateArray())
                {
                    if (field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } unsetName)
                    {
                        unset.Add(unsetName);
                        patches.Add(new LiveFieldRemoved([DataSegment, unsetName]));
                    }
                }
                continue;
            }
            var name = property.Name;
            set[name] = property.Value;
            patches.Add(new LiveFieldSet([DataSegment, name], property.Value));
        }
        var content = SdkTransport.Json(changes, SdkWireJsonContext.Default.JsonElement);
        return MutateAsync(
            id,
            new OptimisticUpdate(set, unset, patches),
            HttpMethod.Patch,
            _collection.DocumentPath(id),
            content,
            cancellationToken);
    }

    public Task<LiveMutationOutcome> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return MutateAsync(id, new OptimisticDelete(id), HttpMethod.Delete, _collection.DocumentPath(id), null, cancellationToken);
    }

    private async Task<LiveMutationOutcome> MutateAsync(
        string id,
        OptimisticChange change,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        PendingMutation pending;
        lock (Gate)
        {
            if (IsClosedLocked)
            {
                content?.Dispose();
                return new MutationRejected(id, new TransportFailure("The live query is closed.") { Code = LiveErrorCodes.Closed });
            }
            pending = _overlay.Add(id, change);
        }
        PublishAndNotify();
        LiveWriteOutcome written;
        try
        {
            written = await SendAsync(change, method, path, content, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Rollback(pending);
            throw;
        }
        return written switch
        {
            LiveWriteAccepted accepted => await AwaitSettledAsync(pending, accepted, cancellationToken).ConfigureAwait(false),
            ApiFailure failure => Failed(pending, failure),
        };
    }

    private Task<LiveWriteOutcome> SendAsync(
        OptimisticChange change,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken) => change switch
        {
            OptimisticDelete => _collection.Transport.SendTrackedJsonAsync<DeletedResponse, LiveWriteOutcome>(
                method,
                path,
                content,
                Session.StreamHeaders(),
                SdkWireJsonContext.Default.DeletedResponse,
                static (_, bookmark) => new LiveWriteAccepted(null, ParseBookmark(bookmark)),
                cancellationToken),
            OptimisticInsert or OptimisticUpdate => _collection.Transport.SendTrackedJsonAsync<StoredDocument, LiveWriteOutcome>(
                method,
                path,
                content,
                Session.StreamHeaders(),
                SdkWireJsonContext.Default.StoredDocument,
                static (document, bookmark) => new LiveWriteAccepted(document, ParseBookmark(bookmark)),
                cancellationToken),
        };

    private async Task<LiveMutationOutcome> AwaitSettledAsync(
        PendingMutation pending,
        LiveWriteAccepted accepted,
        CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (IsClosedLocked)
            {
                return new MutationTimedOut(pending.Id, accepted.Bookmark);
            }
            _overlay.Accept(pending, accepted, HealthyLocked ? Position : null);
        }
        PublishAndNotify();
        Session.AwaitSettle(pending);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(Session.Options.MutationTimeout, Session.TimeProvider, timeout.Token);
        var finished = await Task.WhenAny(pending.Settled.Task, delay).ConfigureAwait(false);
        await timeout.CancelAsync().ConfigureAwait(false);
        if (finished == pending.Settled.Task && await pending.Settled.Task.ConfigureAwait(false))
        {
            return new MutationSettled(pending.Id, accepted.Bookmark);
        }
        Session.ForgetSettle(pending);
        Rollback(pending);
        cancellationToken.ThrowIfCancellationRequested();
        return new MutationTimedOut(pending.Id, accepted.Bookmark);
    }

    private LiveMutationOutcome Failed(PendingMutation pending, ApiFailure failure)
    {
        Rollback(pending);
        return failure.OutcomeUnknown
            ? new MutationOutcomeUnknown(pending.Id, failure)
            : new MutationRejected(pending.Id, failure);
    }

    private void Rollback(PendingMutation pending)
    {
        bool removed;
        lock (Gate)
        {
            removed = _overlay.Remove(pending);
        }
        if (removed)
        {
            PublishAndNotify();
        }
    }

    private static void WriteInsert(Utf8JsonWriter writer, string id, JsonElement document)
    {
        writer.WriteStartObject();
        writer.WriteString(IdProperty, id);
        foreach (var property in document.EnumerateObject())
        {
            if (!property.NameEquals(IdProperty))
            {
                property.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    private static CausalBookmark? ParseBookmark(string? raw) => CausalBookmark.TryParse(raw, out var bookmark) ? bookmark : null;
}

internal static class LiveUlid
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const int Length = 26;

    public static string New(DateTimeOffset now)
    {
        Span<byte> bytes = stackalloc byte[16];
        var milliseconds = (ulong)Math.Max(0, now.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteUInt64BigEndian(bytes, milliseconds << 16);
        RandomNumberGenerator.Fill(bytes[6..]);
        var value = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        Span<char> chars = stackalloc char[Length];
        for (var i = Length - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }
}
