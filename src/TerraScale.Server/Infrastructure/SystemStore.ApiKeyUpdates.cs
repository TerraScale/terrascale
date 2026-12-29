using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public async ValueTask<ApiKeyUpdateOutcome> UpdateApiKeyAsync(string projectId, string keyId, UpdateApiKeyRequest request, bool limitsEnforceable, bool functions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Scopes is null && request.Tenants is null && request.ProjectDatabases is null)
        {
            return new SystemValidation("Send scopes, tenants or projectDatabases to change.");
        }

        using var gate = await _apiKeyGates.AcquireAsync(keyId, cancellationToken);
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        if (found is not StoredDocument doc || GetString(doc, "project_id") != projectId)
        {
            return found switch
            {
                StorageFailure s => new SystemStorageError(s.Detail),
                StoredDocument or DocumentNotFound or CollectionNotFound or EngineValidationFailure => new SystemNotFound($"API key '{keyId}' not found."),
            };
        }

        var ledger = await ReadKeyLedgerAsync(doc.Id, null, cancellationToken);
        return ledger switch
        {
            ApiKeyLedgerState { Revoked: true } => new SystemNotFound($"API key '{keyId}' not found."),
            ApiKeyLedgerState state => await ApplyKeyUpdateAsync(doc, request, state.LastUsedAt, limitsEnforceable, functions, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<ApiKeyUpdateOutcome> ApplyKeyUpdateAsync(StoredDocument doc, UpdateApiKeyRequest request, DateTimeOffset? lastUsed, bool limitsEnforceable, bool functions, CancellationToken cancellationToken)
    {
        var scopes = StoredScopes(doc);
        if (request.Scopes is { } requested)
        {
            switch (ApiKeyScopePolicy.Parse(requested, functions))
            {
                case ApiKeyScopesParsed parsed:
                    scopes = parsed.Scopes;
                    break;
                case ApiKeyScopesInvalid invalid:
                    return new SystemValidation(invalid.Message);
            }
        }

        var access = ApiKeyTenantAccess.Resolve(OptionalString(doc, ApiKeyTenantAccessField), scopes);
        if (request.Tenants is { } tenants)
        {
            switch (ApiKeyTenantAccess.Parse(tenants, scopes))
            {
                case ApiKeyTenantsParsed parsed:
                    access = parsed.Access;
                    break;
                case ApiKeyTenantsInvalid invalid:
                    return new SystemValidation(invalid.Message);
            }
        }

        var projectDatabases = request.ProjectDatabases ?? ReachesProjectDatabases(doc);
        if (!limitsEnforceable && NeedsGuard(scopes, access, projectDatabases))
        {
            return new KeyLimitsUnavailable(FleetKeyAccess.UnavailableMessage);
        }

        var fields = ScopeFields(scopes, access, projectDatabases);

        var updated = await engine.UpdateDocumentAsync(SystemDb, ApiKeysCol, doc.Id, BuildJson(fields), partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument stored => ToScopedApiKeyInfo(stored, lastUsed),
            DocumentNotFound => new SystemNotFound($"API key '{doc.Id}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static ApiKeyScopes StoredScopes(StoredDocument doc) =>
        OptionalString(doc, ApiKeyGuardedScopesField) is { } guarded
            ? ApiKeyScopePolicy.FromStored(guarded)
            : ApiKeyScopePolicy.FromStored(OptionalString(doc, ApiKeyScopesField));

    private static bool NeedsGuard(ApiKeyScopes scopes, ApiKeyTenantAccess access, bool projectDatabases) =>
        !projectDatabases || (!access.IsAll && (!access.Derived || (scopes & ApiKeyScopes.TenancyManage) != 0));

    private static Dictionary<string, object?> ScopeFields(ApiKeyScopes scopes, ApiKeyTenantAccess access, bool projectDatabases)
    {
        var fields = new Dictionary<string, object?>
        {
            [ApiKeyTenantAccessField] = access.ToStored(),
            [ApiKeyProjectDatabasesField] = projectDatabases ? "true" : "false",
        };
        PutScopes(fields, scopes, access, projectDatabases);
        return fields;
    }

    private static void PutScopes(Dictionary<string, object?> fields, ApiKeyScopes scopes, ApiKeyTenantAccess access, bool projectDatabases)
    {
        var guarded = NeedsGuard(scopes, access, projectDatabases);
        fields[ApiKeyScopesField] = guarded ? GuardedScopesMarker : ApiKeyScopePolicy.ToStored(scopes);
        fields[ApiKeyGuardedScopesField] = guarded ? ApiKeyScopePolicy.ToStored(scopes) : null;
    }
}
