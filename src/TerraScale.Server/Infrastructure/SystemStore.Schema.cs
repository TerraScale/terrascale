using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public readonly union RestoreStampOutcome(DateTimeOffset, SystemNotFound, SystemStorageError);

public sealed partial class SystemStore
{
    internal const string TenantBlockedState = "blocked";
    internal const string TenantFailedState = "failed";

    private const int TenantSchemaStateAttempts = 3;

    private static readonly TimeSpan TenantSchemaStateBackoff = TimeSpan.FromMilliseconds(40);

    private readonly union TenantSchemaStepOutcome(DatabaseInfo, SystemNotFound, SystemStorageError, StorageFailure);

    internal static bool HasTenantSchemaState(DatabaseInfo database, string template, int version, string state) =>
        database.Tenant is not { } binding
        || (string.Equals(binding.Template, template, StringComparison.Ordinal)
            && binding.Version == version
            && string.Equals(binding.State, state, StringComparison.Ordinal));

    internal async ValueTask<DatabaseLookupOutcome> RecordTenantSchemaStateAsync(
        DatabaseInfo database,
        string template,
        int version,
        string state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (HasTenantSchemaState(database, template, version, state))
        {
            return database;
        }

        var patch = BuildJson(new Dictionary<string, object?>
        {
            ["tenant_template"] = template,
            ["tenant_version"] = version,
            ["tenant_state"] = state,
        });
        for (var attempt = 1; ; attempt++)
        {
            var step = await RecordTenantSchemaStepAsync(database, patch, cancellationToken);
            switch (step)
            {
                case DatabaseInfo updated:
                    return updated;
                case SystemNotFound missing:
                    return missing;
                case SystemStorageError error:
                    return error;
                case StorageFailure failure when attempt >= TenantSchemaStateAttempts:
                    return new SystemStorageError($"Database '{database.Name}' schema state could not be recorded: {failure.Detail}");
                case StorageFailure:
                    await Task.Delay(TenantSchemaStateBackoff * attempt, timeProvider, cancellationToken);
                    break;
            }
        }
    }

    private async ValueTask<TenantSchemaStepOutcome> RecordTenantSchemaStepAsync(
        DatabaseInfo database,
        System.Text.Json.JsonElement patch,
        CancellationToken cancellationToken)
    {
        using var lease = await _projectDatabaseGates.AcquireAsync(database.ProjectId, cancellationToken);
        var current = await engine.GetDocumentAsync(SystemDb, DatabasesCol, database.Id, cancellationToken: cancellationToken);
        var gone = current switch
        {
            StoredDocument doc when IsSameDatabase(doc, database) => (TenantSchemaStepOutcome?)null,
            StoredDocument => new SystemNotFound($"Database '{database.Name}' was replaced."),
            DocumentNotFound => new SystemNotFound($"Database '{database.Name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => s,
        };
        if (gone is { } stop)
        {
            return stop;
        }

        var updated = await engine.UpdateDocumentAsync(SystemDb, DatabasesCol, database.Id, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToDatabaseInfo(doc),
            DocumentNotFound => new SystemNotFound($"Database '{database.Name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => s,
        };
    }

    private static bool IsSameDatabase(StoredDocument doc, DatabaseInfo database) =>
        doc.CreatedAt == database.CreatedAt
        && string.Equals(GetOptionalString(doc, "project_id"), database.ProjectId, StringComparison.Ordinal)
        && string.Equals(GetOptionalString(doc, "name"), database.Name, StringComparison.Ordinal);

    internal async ValueTask<RestoreStampOutcome> GetRestoreStampAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var key = ProjectDbKey(projectId, databaseName);
        if (!Identifiers.IsValidDocumentId(key))
        {
            return new SystemNotFound(key);
        }

        var found = await engine.GetDocumentAsync(SystemDb, Features.Backups.BackupStore.RestoreEpochsCollection, key, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => doc.UpdatedAt,
            DocumentNotFound => new SystemNotFound(key),
            CollectionNotFound => new SystemNotFound(key),
            EngineValidationFailure => new SystemNotFound(key),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
