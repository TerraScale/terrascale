using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

internal readonly record struct PoolMissing;

internal readonly union PoolFound(StoredDocument, PoolMissing, PoolError);

internal sealed record PoolRevoke(string SessionId, string UserId, string Reason);

internal sealed class PoolWrites
{
    internal List<TransactionOperation> Operations { get; } = [];

    internal List<string?> Versions { get; } = [];

    internal List<PoolRevoke> Revoked { get; } = [];

    internal PoolWrites Create(string collection, string? id, Dictionary<string, object?> data) =>
        Add(new TransactionOperation(TransactionOpKind.Create, collection, id, Json(data)), null);

    internal PoolWrites Update(string collection, StoredDocument document, Dictionary<string, object?> data) =>
        Add(new TransactionOperation(TransactionOpKind.Update, collection, document.Id, Json(data)), document);

    internal PoolWrites Delete(string collection, StoredDocument document) =>
        Add(new TransactionOperation(TransactionOpKind.Delete, collection, document.Id), document);

    internal PoolWrites Put(string collection, string id, Dictionary<string, object?> data) =>
        Add(new TransactionOperation(TransactionOpKind.Upsert, collection, id, Json(data)), null);

    internal PoolWrites Clear(string collection, string id) =>
        Add(new TransactionOperation(TransactionOpKind.Delete, collection, id, IfExists: true), null);

    internal PoolWrites Revoke(StoredDocument session, string reason)
    {
        Revoked.Add(new PoolRevoke(session.Id, session.Text("user_id") ?? string.Empty, reason));
        return Delete(PoolSchema.Sessions, session);
    }

    private PoolWrites Add(TransactionOperation operation, StoredDocument? expected)
    {
        Operations.Add(operation);
        Versions.Add(expected?.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        return this;
    }

    private static JsonElement Json(Dictionary<string, object?> data) => JsonSerializer.SerializeToElement(data, ServerJson.Options);
}

internal static class PoolDocuments
{
    internal static string? Text(this StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? Number(this StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    internal static bool Flag(this StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.True;

    internal static DateTimeOffset? Time(this StoredDocument document, string field) =>
        document.Number(field) is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null;

    internal static JsonElement? Element(this StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var value) && value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? value : null;

    internal static T? Read<T>(this StoredDocument document, string field)
        where T : class => document.Element(field)?.Deserialize<T>(ServerJson.Options);
}

internal sealed class PoolStorage(DocumentEngine engine)
{
    internal const string ConflictCode = "conflict";
    internal const string DuplicateCode = "duplicate";

    internal static readonly PoolError Conflict = new(409, ConflictCode, "The record changed at the same time. Try again.", TimeSpan.FromSeconds(1));
    private static readonly PoolError Duplicate = new(409, DuplicateCode, "A record with this value already exists.");

    internal async ValueTask<PoolFound> GetAsync(string key, string collection, string id, CancellationToken cancellationToken) =>
        !Identifiers.IsValidDocumentId(id)
            ? new PoolMissing()
            : await engine.GetDocumentAsync(key, collection, id, cancellationToken: cancellationToken) switch
            {
                StoredDocument document => document,
                DocumentNotFound => new PoolMissing(),
                EngineValidationFailure => new PoolMissing(),
                CollectionNotFound => NotReady,
                StorageFailure failure => Failed(failure),
            };

    internal async ValueTask<PoolFound> FindAsync(string key, string collection, CancellationToken cancellationToken, params (string Field, string Value)[] matches) =>
        await QueryAsync(key, collection, new QueryRequest(Where: All(matches), Limit: 1, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse { Items: [var document, ..] } => document,
            QueryResponse => new PoolMissing(),
            PoolError error => error,
        };

    internal async ValueTask<PoolResult<QueryResponse>> QueryAsync(string key, string collection, QueryRequest query, CancellationToken cancellationToken) =>
        await engine.QueryAsync(key, collection, query, cancellationToken) switch
        {
            QueryResponse page => page,
            EngineValidationFailure => new PoolError(400, "invalid_cursor", "Use a cursor from a previous page."),
            CollectionNotFound => NotReady,
            StorageFailure failure => Failed(failure),
        };

    internal async ValueTask<PoolResult<PoolDone>> CommitAsync(string key, PoolWrites writes) =>
        await engine.ExecuteTransactionConditionalAsync(
            key, new TransactionRequest(writes.Operations, ReturnDocuments: false), writes.Versions, CancellationToken.None) switch
        {
            TransactionResponse => new PoolDone(),
            PreconditionFailed or DocumentNotFound => Conflict,
            ForeignKeyFailure => Conflict,
            UniqueConstraintFailure => Duplicate,
            CollectionNotFound => NotReady,
            EngineValidationFailure invalid => new PoolError(400, "validation_error", invalid.Message),
            StorageFailure failure => Failed(failure),
        };

    internal static FilterNode Eq(string field, object value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    internal static FilterNode Compare(FilterOperator comparison, string field, object value) =>
        new(comparison, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    internal static FilterNode All(params (string Field, string Value)[] matches) =>
        matches is [var only] ? Eq(only.Field, only.Value) : new FilterNode(FilterOperator.And, Children: [.. matches.Select(static match => Eq(match.Field, match.Value))]);

    private static PoolError NotReady => new(503, "user_pool_not_ready", "This user pool is still being prepared. Try again.", TimeSpan.FromSeconds(1));

    internal static PoolError Failed(StorageFailure failure) => failure.Kind switch
    {
        StorageStrongUnavailable => new PoolError(503, StrongAuthority.UnavailableCode, DocumentEngine.StrongUnavailableDetail, TimeSpan.FromSeconds(1)),
        StorageStrongUndecided => new PoolError(503, StrongAuthority.UndecidedCode, "This change could not be confirmed in time. It may or may not be saved: read the state before you send it again. A one-time code may be used up."),
        StorageContended or StorageNodeRetiring or StorageTimedOut or StorageWriteTimedOut or StorageTransactionTimedOut =>
            new PoolError(503, "user_pool_busy", "The user pool is busy. Try again.", TimeSpan.FromSeconds(1)),
        StorageFault => new PoolError(503, "user_pool_unavailable", "The user pool could not be read or written. Try again.", TimeSpan.FromSeconds(1)),
    };
}
