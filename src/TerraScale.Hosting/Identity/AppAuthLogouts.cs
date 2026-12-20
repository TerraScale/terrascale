using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record PendingLogout(string Id, AppKey Key, string ClientId, string UserId, string Sid, int Attempts);

public sealed class AppAuthLogoutSignal
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Wake() => _signal.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalled = _signal.Reader.WaitToReadAsync(linked.Token).AsTask();
        var delay = Task.Delay(timeout, time, linked.Token);
        await Task.WhenAny(signalled, delay);
        await linked.CancelAsync();
        _signal.Reader.TryRead(out _);
        ct.ThrowIfCancellationRequested();
    }
}

public sealed class AppAuthLogouts(DocumentEngine engine, HostingDatabase database, TimeProvider time)
{
    public const int MaxAttempts = 8;
    public const int Batch = 32;
    private const int LeaseSeconds = 60;
    private const int MaxBackoffSeconds = 3600;

    internal async ValueTask<HostingResult> AddAsync(AppKey key, string clientId, string userId, string sid, CancellationToken ct)
    {
        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var payload = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["project_id"] = key.ProjectId,
            ["app_id"] = key.Id,
            ["app_name"] = key.Name,
            ["client_id"] = clientId,
            ["user_id"] = userId,
            ["sid"] = sid,
            ["attempts"] = 0,
            ["due_at"] = time.GetUtcNow().ToUnixTimeSeconds(),
        }, HostingJson.Options);
        return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.AuthLogouts, payload, id, ct) switch
        {
            StoredDocument => new HostingSuccess(),
            ForeignKeyFailure => HostingError.Missing(),
            UniqueConstraintFailure => HostingError.Conflict(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<IReadOnlyList<PendingLogout>> LeaseAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var where = new FilterNode(FilterOperator.Lte, "due_at", JsonSerializer.SerializeToElement(now, HostingJson.Options));
        var outcome = await engine.QueryAsync(database.DatabaseKey, HostingSchema.AuthLogouts,
            new QueryRequest(Where: where, Sort: [new SortSpec("due_at")], Limit: Batch, IncludeTotal: false), ct);
        if (outcome is not QueryResponse page)
        {
            return [];
        }

        var leased = new List<PendingLogout>(page.Items.Count);
        foreach (var document in page.Items)
        {
            if (Read(document) is not { } pending)
            {
                await engine.DeleteDocumentAsync(database.DatabaseKey, HostingSchema.AuthLogouts, document.Id, ct);
                continue;
            }

            var claim = await MoveAsync(document, pending.Attempts + 1, now + LeaseSeconds, ct);
            if (claim is StoredDocument)
            {
                leased.Add(pending with { Attempts = pending.Attempts + 1 });
            }
        }

        return leased;
    }

    public async ValueTask CompleteAsync(PendingLogout pending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pending);
        await engine.DeleteDocumentAsync(database.DatabaseKey, HostingSchema.AuthLogouts, pending.Id, ct);
    }

    public async ValueTask RetryAsync(PendingLogout pending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Attempts >= MaxAttempts)
        {
            await CompleteAsync(pending, ct);
            return;
        }

        var backoff = Math.Min(MaxBackoffSeconds, 5 * (1 << (2 * (pending.Attempts - 1))));
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["due_at"] = time.GetUtcNow().ToUnixTimeSeconds() + backoff,
        }, HostingJson.Options);
        await engine.UpdateDocumentAsync(database.DatabaseKey, HostingSchema.AuthLogouts, pending.Id, patch, partial: true, cancellationToken: ct);
    }

    private async ValueTask<ConditionalWriteOutcome> MoveAsync(StoredDocument document, int attempts, long due, CancellationToken ct)
    {
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["attempts"] = attempts,
            ["due_at"] = due,
        }, HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(database.DatabaseKey, HostingSchema.AuthLogouts, document.Id, patch,
            partial: true, document.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), ct);
    }

    private static PendingLogout? Read(StoredDocument document)
    {
        var data = document.Data;
        return Text(data, "project_id") is { } project && Text(data, "app_name") is { } app && Text(data, "client_id") is { } client
            && Text(data, "user_id") is { } user && Text(data, "sid") is { } sid
            && data.TryGetValue("attempts", out var attempts) && attempts.TryGetInt32(out var count)
                ? new PendingLogout(document.Id, new AppKey(project, app), client, user, sid, count)
                : null;
    }

    private static string? Text(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
