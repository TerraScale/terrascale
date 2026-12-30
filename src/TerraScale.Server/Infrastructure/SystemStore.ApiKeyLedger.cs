using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal const string ApiKeyLedgerCol = "api_key_ledger";
    internal const string LedgerKeyIdField = "key_id";
    private const string LedgerRevokedAtField = "revoked_at";
    internal const string RevokedEntryPrefix = "revoked_";
    internal const string RetiredEntryPrefix = "retired_";
    internal const string UsageEntryPrefix = "used_";
    internal const string GoneHashEntryPrefix = "gone_";

    private readonly record struct ApiKeyLedgerState(bool Revoked, DateTimeOffset? LastUsedAt);

    private readonly union ApiKeyLedgerOutcome(ApiKeyLedgerState, SystemStorageError);

    private readonly record struct ApiKeyLedgerPage(IReadOnlySet<string> Revoked, IReadOnlyDictionary<string, DateTimeOffset> LastUsed);

    private readonly union ApiKeyLedgerPageOutcome(ApiKeyLedgerPage, SystemStorageError);

    private readonly union LedgerItemsOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);

    private static string RevokedEntryId(string keyId) => RevokedEntryPrefix + keyId;

    private static string RetiredEntryId(string keyHash) => RetiredEntryPrefix + keyHash;

    private static string UsageEntryId(string keyId) => UsageEntryPrefix + keyId;

    private static string GoneHashEntryId(string keyHash) => GoneHashEntryPrefix + keyHash;

    private async ValueTask<ApiKeyResolution> UnknownOrRevokedAsync(string keyHash, CancellationToken cancellationToken) =>
        await QueryLedgerAsync([GoneHashEntryId(keyHash)], cancellationToken) switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } => new UnknownApiKey("API key was revoked. The audit log of its project shows when and why. Create a new key in the console.") { Code = UnauthorizedCaller.RevokedCode },
            IReadOnlyList<StoredDocument> => new UnknownApiKey("Invalid API key."),
            SystemStorageError => new UnauthorizedCaller("Auth storage unavailable."),
        };

    private ValueTask EnsureApiKeyLedgerAsync(CancellationToken cancellationToken) =>
        EnsureCollectionAsync(new CreateCollectionRequest(
            ApiKeyLedgerCol,
            CollectionMode.Schema,
            [
                new FieldDefinition(LedgerKeyIdField, FieldType.Text, Required: true),
                new FieldDefinition(LedgerRevokedAtField, FieldType.DateTime),
                new FieldDefinition(ApiKeyLastUsedAtField, FieldType.DateTime),
            ]), cancellationToken);

    private async ValueTask<ApiKeyLedgerOutcome> ReadKeyLedgerAsync(string keyId, string? keyHash, CancellationToken cancellationToken)
    {
        var usageId = UsageEntryId(keyId);
        string[] ids = keyHash is { } hash
            ? [RevokedEntryId(keyId), RetiredEntryId(hash), usageId]
            : [RevokedEntryId(keyId), usageId];
        var items = await QueryLedgerAsync(ids, cancellationToken);
        return items switch
        {
            IReadOnlyList<StoredDocument> entries => new ApiKeyLedgerState(
                entries.Any(entry => !string.Equals(entry.Id, usageId, StringComparison.Ordinal)),
                entries.FirstOrDefault(entry => string.Equals(entry.Id, usageId, StringComparison.Ordinal)) is { } usage
                    ? OptionalInstant(usage, ApiKeyLastUsedAtField)
                    : null),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<ApiKeyLedgerPageOutcome> ReadKeyLedgerPageAsync(IReadOnlyList<string> keyIds, CancellationToken cancellationToken)
    {
        var revoked = new HashSet<string>(StringComparer.Ordinal);
        var lastUsed = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var chunk in keyIds.Chunk(QueryLimits.MaxInValues / 2))
        {
            string[] ids = [.. chunk.Select(RevokedEntryId), .. chunk.Select(UsageEntryId)];
            var items = await QueryLedgerAsync(ids, cancellationToken);
            var failure = items switch
            {
                IReadOnlyList<StoredDocument> entries => AppendLedgerEntries(entries, revoked, lastUsed),
                SystemStorageError error => error,
            };
            if (failure is { } errorResult)
            {
                return errorResult;
            }
        }

        return new ApiKeyLedgerPage(revoked, lastUsed);
    }

    private static SystemStorageError? AppendLedgerEntries(
        IReadOnlyList<StoredDocument> entries,
        HashSet<string> revoked,
        Dictionary<string, DateTimeOffset> lastUsed)
    {
        foreach (var entry in entries)
        {
            var keyId = GetString(entry, LedgerKeyIdField);
            if (entry.Id.StartsWith(UsageEntryPrefix, StringComparison.Ordinal))
            {
                if (OptionalInstant(entry, ApiKeyLastUsedAtField) is { } used)
                {
                    lastUsed[keyId] = used;
                }
            }
            else
            {
                revoked.Add(keyId);
            }
        }

        return null;
    }

    private async ValueTask<LedgerItemsOutcome> QueryLedgerAsync(string[] ids, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ids, ServerJson.Options);
        using var json = JsonDocument.Parse(bytes);
        var res = await engine.QueryAsync(
            SystemDb,
            ApiKeyLedgerCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", json.RootElement.Clone()),
                Limit: ids.Length,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (LedgerItemsOutcome)r.Items,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public TransactionOperation CreateKeyRevocationLedgerOperation(string keyId) =>
        CreateKeyRevocationLedgerOperation(RevokedEntryId(keyId), keyId);

    private TransactionOperation CreateKeyRevocationLedgerOperation(string entryId, string keyId) =>
        new(TransactionOpKind.Upsert, ApiKeyLedgerCol, entryId, KeyRevocationData(keyId));

    private JsonElement KeyRevocationData(string keyId) =>
        BuildJson(new Dictionary<string, object?>
        {
            [LedgerKeyIdField] = keyId,
            [LedgerRevokedAtField] = FormatInstant(timeProvider.GetUtcNow()),
        });

    private async ValueTask<SystemStorageError?> RecordKeyRevocationAsync(string entryId, string keyId, CancellationToken cancellationToken)
    {
        var written = await engine.UpsertDocumentAsync(SystemDb, ApiKeyLedgerCol, entryId, KeyRevocationData(keyId), cancellationToken);
        return written switch
        {
            StoredDocument => null,
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async Task RecordKeyUsageAsync(string keyId, DateTimeOffset usedAt)
    {
        await Task.Yield();
        var entry = BuildJson(new Dictionary<string, object?>
        {
            [LedgerKeyIdField] = keyId,
            [ApiKeyLastUsedAtField] = FormatInstant(usedAt),
        });
        var written = await engine.UpsertDocumentAsync(SystemDb, ApiKeyLedgerCol, UsageEntryId(keyId), entry, CancellationToken.None);
        var recorded = written switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            EngineValidationFailure => false,
            UniqueConstraintFailure => false,
            ForeignKeyFailure => false,
            StorageFailure => false,
        };
        if (!recorded)
        {
            ForgetKeyUsage(keyId);
        }
    }

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        (first, second) switch
        {
            ({ } a, { } b) => a >= b ? a : b,
            ({ } a, null) => a,
            (null, var b) => b,
        };
}
