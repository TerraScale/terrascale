using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Local;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal async ValueTask<SystemStorageError?> EnsureLocalProjectAsync(LocalServerOptions options, CancellationToken cancellationToken)
    {
        var owner = await EnsureLocalDocumentAsync(AuthDb, UsersCol, LocalServerOptions.OwnerId, new Dictionary<string, object?>
        {
            ["email"] = LocalServerOptions.OwnerEmail,
            ["name"] = LocalServerOptions.ProjectName,
            ["password_hash"] = string.Empty,
            [EmailVerifiedField] = true,
        }, cancellationToken);
        if (owner is not null)
        {
            return owner;
        }

        var project = await EnsureLocalDocumentAsync(SystemDb, ProjectsCol, LocalServerOptions.ProjectId, new Dictionary<string, object?>
        {
            ["owner_id"] = LocalServerOptions.OwnerId,
            ["name"] = LocalServerOptions.ProjectName,
        }, cancellationToken);
        if (project is not null)
        {
            return project;
        }

        var known = await ResolveApiKeyHashAsync(crypto.HashToken(options.ApiKey), cancellationToken);
        return known switch
        {
            CachedApiKey => null,
            UnauthorizedCaller failure => new SystemStorageError(failure.Reason),
            UnknownApiKey => await InsertLocalKeyAsync(options.ApiKey, cancellationToken),
        };
    }

    private async ValueTask<SystemStorageError?> InsertLocalKeyAsync(string secret, CancellationToken cancellationToken)
    {
        var created = await InsertApiKeySecretAsync(
            LocalServerOptions.ProjectId,
            LocalServerOptions.ProjectName,
            new KeyGrant(ApiKeyScopes.All, ApiKeyTenantAccess.ExplicitAll, ProjectDatabases: true),
            expiresAt: null,
            createdBy: null,
            secret,
            cancellationToken);
        return created switch
        {
            CreatedApiKeyResponse => null,
            SystemValidation invalid => new SystemStorageError(invalid.Message),
            KeyLimitsUnavailable unavailable => new SystemStorageError(unavailable.Message),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<SystemStorageError?> EnsureLocalDocumentAsync(
        string database,
        string collection,
        string id,
        Dictionary<string, object?> fields,
        CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(database, collection, id, cancellationToken: cancellationToken);
        if (found is StoredDocument)
        {
            return null;
        }

        var inserted = await engine.InsertDocumentAsync(database, collection, BuildJson(fields), id, cancellationToken);
        return inserted switch
        {
            StoredDocument => null,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
