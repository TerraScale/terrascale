using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

internal sealed record AuthGrantData(
    string Account,
    string Session,
    string Scope,
    string Nonce,
    string RedirectUri,
    string Challenge,
    long AuthTime,
    string Code,
    int Generation = 0,
    long RefreshUntil = 0,
    int RefreshIdle = 0,
    bool Offline = false,
    long IdleUntil = 0);

internal sealed record AuthGrant(
    string Id,
    string ClientId,
    string UserId,
    string State,
    long ExpiresAt,
    AuthGrantData Data,
    DateTimeOffset UpdatedAt);

internal readonly record struct NoAuthGrant;

internal readonly union AuthGrantResult(AuthGrant, NoAuthGrant, HostingError);

internal sealed record EndedGrant(string ClientId, string Session);

internal sealed record EndedGrants(IReadOnlyList<EndedGrant> Items);

internal readonly union EndedGrantsResult(EndedGrants, HostingError);

public sealed class AppAuthGrants(DocumentEngine engine, HostingDatabase database, TimeProvider time)
{
    internal const string CodeState = "code";
    internal const string ActiveState = "active";
    internal const string RevokedState = "revoked";
    private const int SweepBatch = 200;

    internal async ValueTask<HostingResult> InsertAsync(AppKey key, AuthGrant grant, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["project_id"] = key.ProjectId,
            ["app_id"] = key.Id,
            ["client_id"] = grant.ClientId,
            ["user_id"] = grant.UserId,
            ["state"] = grant.State,
            ["expires_at"] = grant.ExpiresAt,
            ["grant"] = grant.Data,
        }, HostingJson.Options);
        return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.AuthGrants, payload, grant.Id, ct) switch
        {
            StoredDocument => new HostingSuccess(),
            ForeignKeyFailure => HostingError.Missing(),
            UniqueConstraintFailure => HostingError.Conflict(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal async ValueTask<AuthGrantResult> GetAsync(AppKey key, string id, CancellationToken ct)
    {
        if (id is not { Length: 32 } || !Identifiers.IsValidDocumentId(id))
        {
            return new NoAuthGrant();
        }

        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.AuthGrants, id, cancellationToken: ct) switch
        {
            StoredDocument document => Read(key, document),
            DocumentNotFound => new NoAuthGrant(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal async ValueTask<HostingResult> MoveAsync(AuthGrant grant, string state, long expiresAt, CancellationToken ct)
    {
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["state"] = state,
            ["expires_at"] = expiresAt,
            ["grant"] = grant.Data,
        }, HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.AuthGrants,
            grant.Id,
            patch,
            partial: true,
            grant.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            ct) switch
        {
            StoredDocument => new HostingSuccess(),
            PreconditionFailed or DocumentNotFound => HostingError.Conflict(),
            ForeignKeyFailure or UniqueConstraintFailure or CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal async ValueTask<HostingResult> RevokeAsync(string id, CancellationToken ct)
    {
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal) { ["state"] = RevokedState }, HostingJson.Options);
        return await engine.UpdateDocumentAsync(database.DatabaseKey, HostingSchema.AuthGrants, id, patch, partial: true, cancellationToken: ct) switch
        {
            StoredDocument or DocumentNotFound => new HostingSuccess(),
            ForeignKeyFailure or UniqueConstraintFailure or CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal async ValueTask<EndedGrantsResult> RevokeSessionAsync(AppKey key, string userId, string sessionId, bool keepOffline, CancellationToken ct)
    {
        var where = new FilterNode(FilterOperator.And, Children: [Eq("app_id", key.Id), Eq("user_id", userId), Eq("state", ActiveState)]);
        var ended = new List<EndedGrant>();
        string? cursor = null;
        do
        {
            var outcome = await engine.QueryAsync(database.DatabaseKey, HostingSchema.AuthGrants,
                new QueryRequest(Where: where, Limit: SweepBatch, Cursor: cursor, IncludeTotal: false), ct);
            if (outcome is not QueryResponse page)
            {
                return HostingError.Storage();
            }

            foreach (var item in page.Items)
            {
                if (Read(key, item) is not AuthGrant grant || grant.Data.Session != sessionId)
                {
                    continue;
                }

                if (!(keepOffline && grant.Data.Offline) && await RevokeAsync(grant.Id, ct) is HostingError failure)
                {
                    return failure;
                }

                ended.Add(new EndedGrant(grant.ClientId, grant.Data.Session));
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return new EndedGrants(ended);
    }

    internal async ValueTask<EndedGrantsResult> DeleteForUserAsync(AppKey key, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var where = new FilterNode(FilterOperator.And, Children: [Eq("app_id", key.Id), Eq("user_id", userId)]);
        var ended = new List<EndedGrant>();
        while (true)
        {
            var outcome = await engine.QueryAsync(database.DatabaseKey, HostingSchema.AuthGrants,
                new QueryRequest(Where: where, Limit: SweepBatch, IncludeTotal: false), ct);
            if (outcome is not QueryResponse page)
            {
                return HostingError.Storage();
            }

            foreach (var item in page.Items)
            {
                if (Read(key, item) is AuthGrant { State: ActiveState } grant)
                {
                    ended.Add(new EndedGrant(grant.ClientId, grant.Data.Session));
                }
            }

            if (await DeleteAllAsync(page.Items, ct) is HostingError failure)
            {
                return failure;
            }

            if (page.Items.Count < SweepBatch)
            {
                return new EndedGrants(ended);
            }
        }
    }

    public async ValueTask<int> SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var where = new FilterNode(FilterOperator.Lt, "expires_at", JsonSerializer.SerializeToElement(now, HostingJson.Options));
        var outcome = await engine.QueryAsync(database.DatabaseKey, HostingSchema.AuthGrants,
            new QueryRequest(Where: where, Limit: SweepBatch, IncludeTotal: false), ct);
        if (outcome is not QueryResponse page)
        {
            return 0;
        }

        return await DeleteAllAsync(page.Items, ct) is HostingSuccess ? page.Items.Count : 0;
    }

    private async ValueTask<HostingResult> DeleteAllAsync(IReadOnlyList<StoredDocument> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            var deleted = await engine.DeleteDocumentAsync(database.DatabaseKey, HostingSchema.AuthGrants, item.Id, ct);
            if (deleted is not (DocumentDeleted or DocumentNotFound))
            {
                return HostingError.Storage();
            }
        }

        return new HostingSuccess();
    }

    private static AuthGrantResult Read(AppKey key, StoredDocument document)
    {
        var data = document.Data;
        if (!Text(data, "project_id", out var project) || project != key.ProjectId || !Text(data, "app_id", out var app) || app != key.Id)
        {
            return new NoAuthGrant();
        }

        try
        {
            if (!Text(data, "client_id", out var client) || !Text(data, "user_id", out var user) || !Text(data, "state", out var state)
                || !data.TryGetValue("expires_at", out var expires) || !expires.TryGetInt64(out var expiresAt)
                || !data.TryGetValue("grant", out var json) || json.Deserialize<AuthGrantData>(HostingJson.Options) is not { } grant)
            {
                return HostingError.Storage();
            }

            return new AuthGrant(document.Id, client, user, state, expiresAt, grant, document.UpdatedAt);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return HostingError.Storage();
        }
    }

    private static bool Text(IReadOnlyDictionary<string, JsonElement> data, string field, out string value)
    {
        value = data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";
        return value.Length != 0;
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, HostingJson.Options));
}
