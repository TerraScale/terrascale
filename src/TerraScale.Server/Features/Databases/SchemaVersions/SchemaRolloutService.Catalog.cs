using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed partial class SchemaRolloutService
{
    private IDisposable[]? _subscriptions;

    public static bool IsCatalogPending(DatabaseInfo database) =>
        database.Tenant is { State: SystemStore.TenantPendingState, Template: { Length: > 0 }, Version: > 0 };

    private static GetSchemaRolloutRecordOutcome Fresh(GetSchemaRolloutRecordOutcome found, DatabaseInfo database) =>
        found switch
        {
            SchemaRolloutRecord record when record.UpdatedAt < database.CreatedAt => new SchemaRecordAbsent(),
            SchemaRolloutRecord record => record,
            SchemaRecordAbsent absent => absent,
            SchemaVersionStorageFailure failure => failure,
        };

    private async ValueTask<bool> RestoredAfterAsync(DatabaseInfo database, GetSchemaRolloutRecordOutcome found, CancellationToken cancellationToken)
    {
        if (found is not SchemaRolloutRecord { State: SchemaRolloutStates.Applied } record)
        {
            return false;
        }

        var stamp = await systemStore.GetRestoreStampAsync(database.ProjectId, database.Name, cancellationToken);
        return stamp switch
        {
            DateTimeOffset restoredAt => restoredAt > record.UpdatedAt,
            SystemNotFound => false,
            SystemStorageError => true,
        };
    }

    private static string? CatalogState(DatabaseInfo database, string rolloutState) =>
        rolloutState switch
        {
            SchemaRolloutStates.Pending when IsCatalogPending(database) => SystemStore.TenantPendingState,
            SchemaRolloutStates.Pending => null,
            SchemaRolloutStates.Applied or SchemaRolloutStates.Current => SystemStore.TenantReadyState,
            SchemaRolloutStates.Blocked when database.Tenant is { State: SystemStore.TenantReadyState } => null,
            SchemaRolloutStates.Blocked => SystemStore.TenantBlockedState,
            SchemaRolloutStates.Failed when IsCatalogPending(database) => null,
            SchemaRolloutStates.Failed => SystemStore.TenantFailedState,
            string => null,
        };

    private async ValueTask<string?> RecordCatalogAsync(
        DatabaseInfo database,
        string template,
        int version,
        string rolloutState,
        CancellationToken cancellationToken)
    {
        if (database.Tenant is null || CatalogState(database, rolloutState) is not { } state)
        {
            return null;
        }

        var recorded = await systemStore.RecordTenantSchemaStateAsync(database, template, version, state, cancellationToken);
        return recorded switch
        {
            DatabaseInfo updated => Forget(updated),
            SystemNotFound missing => missing.Message,
            SystemStorageError error => error.Message,
        };
    }

    private string? Forget(DatabaseInfo database)
    {
        _settled.TryRemove(SystemStore.ResolveEngineKey(database.ProjectId, database.Name), out _);
        return null;
    }

    private async ValueTask<SchemaRolloutItem> SettleRecordAsync(DatabaseInfo database, SchemaRolloutRecord record, CancellationToken cancellationToken)
    {
        var catalog = await RecordCatalogAsync(database, record.Template, record.Version, record.State, cancellationToken);
        if (catalog is { } error)
        {
            return Item(
                database.Name,
                SchemaRolloutStates.Failed,
                record.Changes,
                $"The {record.State} result was recorded but the database catalog could not be updated: {error}. Retry the rollout; completed changes are not repeated.");
        }

        var superseded = await templates.SupersedePendingAsync(database.ProjectId, database.Id, record.Id, cancellationToken);
        return superseded switch
        {
            SchemaRecordsRemoved => Item(database.Name, record.State, record.Changes, record.Error),
            SchemaVersionStorageFailure failure => Item(
                database.Name,
                SchemaRolloutStates.Failed,
                record.Changes,
                $"Older deferred rollouts could not be replaced: {failure.Message}. Retry the rollout; completed changes are not repeated."),
        };
    }

    private void EnsureSubscribed()
    {
        if (Volatile.Read(ref _subscriptions) is not null)
        {
            return;
        }

        IDisposable[] created =
        [
            engine.AddDatabaseRestoredListener(restored => _settled.TryRemove(restored.DatabaseKey, out _)),
            engine.AddDatabaseDeletedListener(deleted => _settled.TryRemove(deleted.DatabaseKey, out _)),
        ];
        if (Interlocked.CompareExchange(ref _subscriptions, created, null) is null)
        {
            return;
        }

        foreach (var subscription in created)
        {
            subscription.Dispose();
        }
    }

    private void DisposeSubscriptions()
    {
        if (Interlocked.Exchange(ref _subscriptions, null) is not { } subscriptions)
        {
            return;
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }
    }
}
