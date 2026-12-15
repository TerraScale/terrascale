using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using static TerraScale.Server.Features.DashboardPreferences.DashboardPreferencesSchema;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed partial class DashboardPreferencesStore
{
    private const int MaxClearBatch = 1000;

    public async ValueTask<PreferenceReadOutcome> GetPreferencesAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var personal = await ResolvePersonalAsync(userId, cancellationToken);
        return personal switch
        {
            PersonalDatabase database => await ReadStateAsync(database.EngineKey, projectId, cancellationToken),
            PreferencesUnreserved => Empty(projectId),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<PreferenceWriteOutcome> PinDatabaseAsync(
        string projectId,
        string userId,
        string database,
        CancellationToken cancellationToken)
    {
        var check = await CheckDatabaseAsync(projectId, database, cancellationToken);
        return check switch
        {
            DatabaseInfo info => await ChangePersonalAsync(projectId, userId, key => PinAsync(key, projectId, info.Name, cancellationToken), cancellationToken),
            SystemNotFound nf => nf,
            SystemValidation v => v,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<PreferenceWriteOutcome> UnpinDatabaseAsync(
        string projectId,
        string userId,
        string database,
        CancellationToken cancellationToken) =>
        ValidateDatabaseName(database) is { } invalid
            ? invalid
            : await ChangePersonalAsync(
                projectId,
                userId,
                key => DeleteRowAsync(key, PinsCollection, ScopedId(projectId, database), cancellationToken),
                cancellationToken);

    public async ValueTask<PreferenceWriteOutcome> RecordRecentAsync(
        string projectId,
        string userId,
        string database,
        CancellationToken cancellationToken)
    {
        var check = await CheckDatabaseAsync(projectId, database, cancellationToken);
        return check switch
        {
            DatabaseInfo info => await ChangePersonalAsync(projectId, userId, key => TouchRecentAsync(key, projectId, info.Name, cancellationToken), cancellationToken),
            SystemNotFound nf => nf,
            SystemValidation v => v,
            SystemStorageError s => s,
        };
    }

    public ValueTask<PreferenceWriteOutcome> ClearRecentsAsync(string projectId, string userId, CancellationToken cancellationToken) =>
        ChangePersonalAsync(
            projectId,
            userId,
            key => DeleteRowsAsync(key, RecentsCollection, projectId, SelectedAtField, 0, cancellationToken),
            cancellationToken);

    public async ValueTask<PreferenceWriteOutcome> SetFilterAsync(
        string projectId,
        string userId,
        DirectoryViewFilter? filter,
        CancellationToken cancellationToken)
    {
        var validated = ValidateFilter(filter);
        return validated switch
        {
            DirectoryViewFilter clean when IsEmpty(clean) => await ClearFilterAsync(projectId, userId, cancellationToken),
            DirectoryViewFilter clean => await ChangePersonalAsync(projectId, userId, key => SaveFilterAsync(key, projectId, clean, cancellationToken), cancellationToken),
            SystemValidation invalid => invalid,
        };
    }

    public ValueTask<PreferenceWriteOutcome> ClearFilterAsync(string projectId, string userId, CancellationToken cancellationToken) =>
        ChangePersonalAsync(
            projectId,
            userId,
            key => DeleteRowAsync(key, FiltersCollection, projectId, cancellationToken),
            cancellationToken);

    private async ValueTask<PersonalDatabaseOutcome> ResolvePersonalAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await LookupPersonalAsync(userId, cancellationToken);
        return found switch
        {
            PersonalDatabase database => database,
            PreferencesUnreserved unreserved => await HealPersonalAsync(userId, unreserved, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PersonalDatabaseOutcome> HealPersonalAsync(
        string userId,
        PreferencesUnreserved unreserved,
        CancellationToken cancellationToken)
    {
        var healed = await personalTenants.HealConsoleAsync(userId, cancellationToken);
        return healed switch
        {
            PersonalTenantReady => await LookupPersonalAsync(userId, cancellationToken),
            PersonalTenantSkipped => unreserved,
            PersonalTenantRetry => unreserved,
        };
    }

    private async ValueTask<PersonalDatabaseOutcome> LookupPersonalAsync(string userId, CancellationToken cancellationToken)
    {
        var tenantId = PersonalTenantId(userId);
        var handle = PersonalHandle(tenantId);
        var lookup = await systemStore.GetDatabaseByNameAsync(PlatformIdentity.ProjectId, handle, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info when IsPersonalReservation(info, tenantId) =>
                new PersonalDatabase(SystemStore.ResolveEngineKey(PlatformIdentity.ProjectId, info.Name)),
            DatabaseInfo => Unreserved(),
            SystemNotFound => Unreserved(),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ProjectDatabaseCheckOutcome> CheckDatabaseAsync(string projectId, string database, CancellationToken cancellationToken)
    {
        if (ValidateDatabaseName(database) is { } invalid)
        {
            return invalid;
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => info,
            SystemNotFound => new SystemNotFound($"Database '{database}' not found."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PreferenceWriteOutcome> ChangePersonalAsync(
        string projectId,
        string userId,
        Func<string, ValueTask<PreferenceChangeOutcome>> change,
        CancellationToken cancellationToken)
    {
        var personal = await ResolvePersonalAsync(userId, cancellationToken);
        return personal switch
        {
            PersonalDatabase database => await ApplyPersonalAsync(database.EngineKey, projectId, userId, change, cancellationToken),
            PreferencesUnreserved unreserved => unreserved,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PreferenceWriteOutcome> ApplyPersonalAsync(
        string databaseKey,
        string projectId,
        string userId,
        Func<string, ValueTask<PreferenceChangeOutcome>> change,
        CancellationToken cancellationToken)
    {
        using var lease = await _personalWrites.AcquireAsync(userId, cancellationToken);
        var changed = await change(databaseKey);
        return changed switch
        {
            PreferenceChanged => await ReadStateAsync(databaseKey, projectId, cancellationToken) switch
            {
                DashboardPreferenceState state => state,
                SystemStorageError s => s,
            },
            SystemValidation v => v,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PreferenceReadOutcome> ReadStateAsync(string databaseKey, string projectId, CancellationToken cancellationToken)
    {
        var pinsTask = QueryRowsAsync(databaseKey, PinsCollection, projectId, PinnedAtField, MaxPins, 0, cancellationToken).AsTask();
        var recentsTask = QueryRowsAsync(databaseKey, RecentsCollection, projectId, SelectedAtField, MaxRecents, 0, cancellationToken).AsTask();
        var filterTask = engine.GetDocumentAsync(databaseKey, FiltersCollection, projectId, cancellationToken: cancellationToken).AsTask();
        await Task.WhenAll(pinsTask, recentsTask, filterTask);
        return await pinsTask switch
        {
            IReadOnlyList<StoredDocument> pinRows => await recentsTask switch
            {
                IReadOnlyList<StoredDocument> recentRows => Compose(projectId, pinRows, recentRows, await filterTask),
                SystemStorageError s => s,
            },
            SystemStorageError s => s,
        };
    }

    private static PreferenceReadOutcome Compose(
        string projectId,
        IReadOnlyList<StoredDocument> pins,
        IReadOnlyList<StoredDocument> recents,
        GetDocumentOutcome filter) => filter switch
    {
        StoredDocument doc => State(projectId, pins, recents, ToFilter(doc)),
        DocumentNotFound => State(projectId, pins, recents, null),
        CollectionNotFound => State(projectId, pins, recents, null),
        EngineValidationFailure v => new SystemStorageError(v.Message),
        StorageFailure s => new SystemStorageError(s.Detail),
    };

    private async ValueTask<PreferenceRowsOutcome> QueryRowsAsync(
        string databaseKey,
        string collection,
        string projectId,
        string timeField,
        int limit,
        int offset,
        CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: Eq(ProjectField, projectId),
            Sort: [new SortSpec(timeField, SortDirection.Desc), new SortSpec(DatabaseField)],
            Limit: limit,
            Offset: offset,
            IncludeTotal: false);
        var result = await engine.QueryAsync(databaseKey, collection, query, cancellationToken);
        return result switch
        {
            QueryResponse page => (PreferenceRowsOutcome)page.Items,
            CollectionNotFound => (PreferenceRowsOutcome)Array.Empty<StoredDocument>(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PreferenceChangeOutcome> PinAsync(string databaseKey, string projectId, string database, CancellationToken cancellationToken)
    {
        var id = ScopedId(projectId, database);
        var existing = await engine.GetDocumentAsync(databaseKey, PinsCollection, id, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument => new PreferenceChanged(),
            DocumentNotFound => await AddPinAsync(databaseKey, projectId, database, id, cancellationToken),
            CollectionNotFound => await AddPinAsync(databaseKey, projectId, database, id, cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PreferenceChangeOutcome> AddPinAsync(
        string databaseKey,
        string projectId,
        string database,
        string id,
        CancellationToken cancellationToken)
    {
        var count = await engine.CountDocumentsAsync(databaseKey, PinsCollection, Eq(ProjectField, projectId), cancellationToken);
        return count switch
        {
            long total when total >= MaxPins => new SystemValidation($"You can pin at most {MaxPins} databases per project."),
            long => await UpsertRowAsync(databaseKey, PinsCollection, id, RowPayload(projectId, database, PinnedAtField), cancellationToken),
            CollectionNotFound => await UpsertRowAsync(databaseKey, PinsCollection, id, RowPayload(projectId, database, PinnedAtField), cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PreferenceChangeOutcome> TouchRecentAsync(
        string databaseKey,
        string projectId,
        string database,
        CancellationToken cancellationToken)
    {
        var saved = await UpsertRowAsync(
            databaseKey,
            RecentsCollection,
            ScopedId(projectId, database),
            RowPayload(projectId, database, SelectedAtField),
            cancellationToken);
        return saved switch
        {
            PreferenceChanged => await DeleteRowsAsync(databaseKey, RecentsCollection, projectId, SelectedAtField, MaxRecents, cancellationToken),
            SystemValidation v => v,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PreferenceChangeOutcome> SaveFilterAsync(
        string databaseKey,
        string projectId,
        DirectoryViewFilter filter,
        CancellationToken cancellationToken)
    {
        var values = FilterValues(filter);
        values[ProjectField] = projectId;
        return await UpsertRowAsync(databaseKey, FiltersCollection, projectId, SystemDocuments.BuildJson(values), cancellationToken);
    }

    private async ValueTask<PreferenceChangeOutcome> UpsertRowAsync(
        string databaseKey,
        string collection,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var written = await WriteWithSchemaAsync(
            databaseKey,
            Personal,
            () => engine.UpsertDocumentAsync(databaseKey, collection, id, payload, cancellationToken),
            cancellationToken);
        return written switch
        {
            StoredDocument => new PreferenceChanged(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound nf => new SystemStorageError(nf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PreferenceChangeOutcome> DeleteRowAsync(
        string databaseKey,
        string collection,
        string id,
        CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(databaseKey, collection, id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PreferenceChanged(),
            DocumentNotFound => new PreferenceChanged(),
            CollectionNotFound => new PreferenceChanged(),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PreferenceChangeOutcome> DeleteRowsAsync(
        string databaseKey,
        string collection,
        string projectId,
        string timeField,
        int keep,
        CancellationToken cancellationToken)
    {
        var rows = await QueryRowsAsync(databaseKey, collection, projectId, timeField, MaxClearBatch, keep, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> stale => await DeleteEachAsync(databaseKey, collection, stale, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PreferenceChangeOutcome> DeleteEachAsync(
        string databaseKey,
        string collection,
        IReadOnlyList<StoredDocument> rows,
        CancellationToken cancellationToken)
    {
        foreach (var row in rows)
        {
            var deleted = await DeleteRowAsync(databaseKey, collection, row.Id, cancellationToken);
            SystemStorageError? failure = deleted switch
            {
                PreferenceChanged => null,
                SystemValidation v => new SystemStorageError(v.Message),
                SystemStorageError s => s,
            };
            if (failure is { } error)
            {
                return error;
            }
        }

        return new PreferenceChanged();
    }

    private JsonElement RowPayload(string projectId, string database, string timeField) =>
        SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [ProjectField] = projectId,
            [DatabaseField] = database,
            [timeField] = SystemDocuments.Timestamp(timeProvider.GetUtcNow()),
        });

    private static DashboardPreferenceState State(
        string projectId,
        IReadOnlyList<StoredDocument> pins,
        IReadOnlyList<StoredDocument> recents,
        DirectoryViewFilter? filter) =>
        new(
            projectId,
            [.. pins.Select(static row => new DatabasePin(
                SystemDocuments.ReadRequiredString(row, DatabaseField),
                SystemDocuments.ReadTimestamp(row, PinnedAtField) ?? row.CreatedAt))],
            [.. recents.Select(static row => new RecentDatabase(
                SystemDocuments.ReadRequiredString(row, DatabaseField),
                SystemDocuments.ReadTimestamp(row, SelectedAtField) ?? row.UpdatedAt))],
            filter);

    private static DashboardPreferenceState Empty(string projectId) => new(projectId, [], [], null);

    private static PreferencesUnreserved Unreserved() =>
        new("Your personal console preferences are not provisioned yet. Sign in again or retry shortly.");
}
