using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale.Sdk;

internal enum LiveWriteKind
{
    Insert,
    Update,
    Delete,
}

internal sealed record LiveWriteAccepted(CausalBookmark? Bookmark);

internal readonly union LiveWriteOutcome(LiveWriteAccepted, ApiFailure) : ISdkOutcome<LiveWriteOutcome>
{
    static LiveWriteOutcome ISdkOutcome<LiveWriteOutcome>.FromFailure(ApiFailure failure) => failure;
}

internal sealed class PendingMutation(string id, CausalBookmark? bookmark)
{
    public string Id { get; } = id;

    public CausalBookmark? Bookmark { get; } = bookmark;

    public TaskCompletionSource<bool> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed partial class LiveRowsCore
{
    private const string IdProperty = "id";

    public Task<LiveMutationOutcome> InsertAsync(JsonElement document, CancellationToken cancellationToken)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The document must be a JSON object.", nameof(document));
        }
        string? id = null;
        if (document.TryGetProperty(IdProperty, out var given) && given.ValueKind == JsonValueKind.String && given.GetString() is { Length: > 0 } provided)
        {
            id = provided;
        }
        var resolved = id ?? LiveUlid.New(Session.TimeProvider.GetUtcNow());
        var content = SdkTransport.WriteJson(writer => WriteInsert(writer, resolved, document));
        return MutateAsync(resolved, LiveWriteKind.Insert, HttpMethod.Post, _collection.DocumentsPath, content, cancellationToken);
    }

    public Task<LiveMutationOutcome> UpdateAsync(string id, JsonElement changes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (changes.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The changes must be a JSON object.", nameof(changes));
        }
        var content = SdkTransport.Json(changes, SdkWireJsonContext.Default.JsonElement);
        return MutateAsync(id, LiveWriteKind.Update, HttpMethod.Patch, _collection.DocumentPath(id), content, cancellationToken);
    }

    public Task<LiveMutationOutcome> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return MutateAsync(id, LiveWriteKind.Delete, HttpMethod.Delete, _collection.DocumentPath(id), null, cancellationToken);
    }

    private async Task<LiveMutationOutcome> MutateAsync(
        string id,
        LiveWriteKind kind,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (IsClosedLocked)
            {
                content?.Dispose();
                return new MutationRejected(id, new TransportFailure("The live query is closed.") { Code = LiveErrorCodes.Closed });
            }
        }
        var written = await SendAsync(kind, method, path, content, cancellationToken).ConfigureAwait(false);
        return written switch
        {
            LiveWriteAccepted accepted => await AwaitSettledAsync(new PendingMutation(id, accepted.Bookmark), cancellationToken).ConfigureAwait(false),
            ApiFailure failure => failure.OutcomeUnknown
                ? new MutationOutcomeUnknown(id, failure)
                : new MutationRejected(id, failure),
        };
    }

    private Task<LiveWriteOutcome> SendAsync(
        LiveWriteKind kind,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken) => kind == LiveWriteKind.Delete
        ? _collection.Transport.SendTrackedJsonAsync<DeletedResponse, LiveWriteOutcome>(
            method,
            path,
            content,
            Session.StreamHeaders(),
            SdkWireJsonContext.Default.DeletedResponse,
            static (_, bookmark) => new LiveWriteAccepted(ParseBookmark(bookmark)),
            cancellationToken)
        : _collection.Transport.SendTrackedJsonAsync<StoredDocument, LiveWriteOutcome>(
            method,
            path,
            content,
            Session.StreamHeaders(),
            SdkWireJsonContext.Default.StoredDocument,
            static (_, bookmark) => new LiveWriteAccepted(ParseBookmark(bookmark)),
            cancellationToken);

    private async Task<LiveMutationOutcome> AwaitSettledAsync(PendingMutation pending, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (IsClosedLocked)
            {
                return new MutationTimedOut(pending.Id, pending.Bookmark);
            }
            _pending.Add(pending);
        }
        Session.AwaitSettle(pending);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(Session.Options.MutationTimeout, Session.TimeProvider, timeout.Token);
        var finished = await Task.WhenAny(pending.Settled.Task, delay).ConfigureAwait(false);
        await timeout.CancelAsync().ConfigureAwait(false);
        lock (Gate)
        {
            _pending.Remove(pending);
        }
        if (finished == pending.Settled.Task && await pending.Settled.Task.ConfigureAwait(false))
        {
            return new MutationSettled(pending.Id, pending.Bookmark);
        }
        Session.ForgetSettle(pending);
        cancellationToken.ThrowIfCancellationRequested();
        return new MutationTimedOut(pending.Id, pending.Bookmark);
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
