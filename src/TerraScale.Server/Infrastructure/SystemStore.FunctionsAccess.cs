using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public readonly union ApiKeyFunctionsAccessOutcome(ApiKeyInfo, SystemNotFound, SystemStorageError);

public sealed partial class SystemStore
{
    public async ValueTask<ApiKeyFunctionsAccessOutcome> AddFunctionsAccessAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        if (found is not StoredDocument doc || GetString(doc, "project_id") != projectId)
        {
            return found switch
            {
                StorageFailure failure => new SystemStorageError(failure.Detail),
                CollectionNotFound missing => new SystemStorageError(missing.Name),
                StoredDocument or DocumentNotFound or EngineValidationFailure => new SystemNotFound($"API key '{keyId}' not found."),
            };
        }

        var ledger = await ReadKeyLedgerAsync(doc.Id, null, cancellationToken);
        if (ledger is not ApiKeyLedgerState { Revoked: false } state)
        {
            return ledger switch
            {
                SystemStorageError failure => failure,
                ApiKeyLedgerState => new SystemNotFound($"API key '{keyId}' not found."),
            };
        }

        var scopes = ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField));
        var added = ApiKeyScopePolicy.WithFunctions(scopes);
        if (added == scopes)
        {
            return ToScopedApiKeyInfo(doc, state.LastUsedAt);
        }

        var fields = new Dictionary<string, object?> { [ApiKeyScopesField] = ApiKeyScopePolicy.ToStored(added) };
        return await engine.UpdateDocumentAsync(SystemDb, ApiKeysCol, doc.Id, BuildJson(fields), partial: true, cancellationToken) switch
        {
            StoredDocument updated => ToScopedApiKeyInfo(updated, state.LastUsedAt),
            DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
            CollectionNotFound missing => new SystemStorageError(missing.Name),
            EngineValidationFailure invalid => new SystemStorageError(invalid.Message),
            UniqueConstraintFailure unique => new SystemStorageError(unique.Detail),
            ForeignKeyFailure foreign => new SystemStorageError(foreign.Detail),
            StorageFailure failure => new SystemStorageError(failure.Detail),
        };
    }
}
