using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using static TerraScale.Server.Features.DashboardPreferences.DashboardPreferencesSchema;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed partial class DashboardPreferencesStore(
    DocumentEngine engine,
    SystemStore systemStore,
    PersonalTenants personalTenants,
    TimeProvider timeProvider) : IDisposable, IServerInitializer
{
    private readonly KeyedGatePool _projectWrites = new();
    private readonly KeyedGatePool _personalWrites = new();

    int IServerInitializer.Order => 2;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        if (!PlatformStorage.IsSplit)
        {
            return new StartupReady();
        }

        return await EnsureSchemaAsync(SystemStore.DashboardDb, Shared, cancellationToken) switch
        {
            DashboardSchemaReady => new StartupReady(),
            SystemStorageError error => new StartupFailed(nameof(DashboardPreferencesStore), error.Message),
        };
    }

    public void Dispose()
    {
        _projectWrites.Dispose();
        _personalWrites.Dispose();
    }

    public async ValueTask<DirectoryViewListOutcome> ListViewsAsync(string projectId, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: Eq(ProjectField, projectId),
            Sort: [new SortSpec(NameField)],
            Limit: MaxViews,
            IncludeTotal: false);
        var result = await engine.QueryAsync(SystemStore.DashboardDb, ViewsCollection, query, cancellationToken);
        return result switch
        {
            QueryResponse page => await WithDefaultAsync(projectId, [.. page.Items.Select(ToView)], cancellationToken),
            CollectionNotFound => new DirectoryViewList([], null),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DirectoryViewSaveOutcome> CreateViewAsync(
        string projectId,
        string userId,
        SaveDirectoryViewRequest? request,
        CancellationToken cancellationToken)
    {
        var validated = ValidateView(request);
        return validated switch
        {
            ValidatedView view => await CreateValidatedAsync(projectId, userId, view, cancellationToken),
            SystemValidation invalid => invalid,
        };
    }

    public async ValueTask<DirectoryViewSaveOutcome> UpdateViewAsync(
        string projectId,
        string viewId,
        string userId,
        SaveDirectoryViewRequest? request,
        CancellationToken cancellationToken)
    {
        var validated = ValidateView(request);
        return validated switch
        {
            ValidatedView view => await UpdateValidatedAsync(projectId, viewId, userId, view, cancellationToken),
            SystemValidation invalid => invalid,
        };
    }

    public async ValueTask<DirectoryViewRemoveOutcome> DeleteViewAsync(string projectId, string viewId, CancellationToken cancellationToken)
    {
        using var lease = await _projectWrites.AcquireAsync(projectId, cancellationToken);
        var lookup = await LookupViewAsync(projectId, viewId, cancellationToken);
        return lookup switch
        {
            DirectoryView view => await RemoveViewAsync(projectId, view.Id, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<DirectoryDefaultOutcome> SetDefaultViewAsync(
        string projectId,
        string viewId,
        string userId,
        CancellationToken cancellationToken)
    {
        using var lease = await _projectWrites.AcquireAsync(projectId, cancellationToken);
        var lookup = await LookupViewAsync(projectId, viewId, cancellationToken);
        return lookup switch
        {
            DirectoryView view => await SaveDefaultAsync(projectId, view.Id, userId, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<DirectoryDefaultOutcome> ClearDefaultViewAsync(string projectId, CancellationToken cancellationToken)
    {
        using var lease = await _projectWrites.AcquireAsync(projectId, cancellationToken);
        var deleted = await engine.DeleteDocumentAsync(SystemStore.DashboardDb, DefaultsCollection, projectId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new DirectoryViewDefault(projectId, null),
            DocumentNotFound => new DirectoryViewDefault(projectId, null),
            CollectionNotFound => new DirectoryViewDefault(projectId, null),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DirectoryViewListOutcome> WithDefaultAsync(
        string projectId,
        DirectoryView[] items,
        CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.DashboardDb, DefaultsCollection, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => new DirectoryViewList(items, ExistingDefault(items, SystemDocuments.ReadString(doc, ViewField))),
            DocumentNotFound => new DirectoryViewList(items, null),
            CollectionNotFound => new DirectoryViewList(items, null),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static string? ExistingDefault(DirectoryView[] items, string? viewId) =>
        viewId is not null && Array.Exists(items, view => string.Equals(view.Id, viewId, StringComparison.Ordinal)) ? viewId : null;

    private async ValueTask<DirectoryViewSaveOutcome> CreateValidatedAsync(
        string projectId,
        string userId,
        ValidatedView view,
        CancellationToken cancellationToken)
    {
        using var lease = await _projectWrites.AcquireAsync(projectId, cancellationToken);
        var count = await engine.CountDocumentsAsync(SystemStore.DashboardDb, ViewsCollection, Eq(ProjectField, projectId), cancellationToken);
        return count switch
        {
            long total when total >= MaxViews => new SystemValidation($"A project can have at most {MaxViews} saved views."),
            long => await InsertViewAsync(projectId, userId, view, cancellationToken),
            CollectionNotFound => await InsertViewAsync(projectId, userId, view, cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DirectoryViewSaveOutcome> InsertViewAsync(
        string projectId,
        string userId,
        ValidatedView view,
        CancellationToken cancellationToken)
    {
        var payload = ViewPayload(projectId, view, userId, userId);
        var written = await WriteWithSchemaAsync(
            SystemStore.DashboardDb,
            Shared,
            () => engine.InsertDocumentAsync(SystemStore.DashboardDb, ViewsCollection, payload, cancellationToken: cancellationToken),
            cancellationToken);
        return MapViewWrite(written, view.Name);
    }

    private async ValueTask<DirectoryViewSaveOutcome> UpdateValidatedAsync(
        string projectId,
        string viewId,
        string userId,
        ValidatedView view,
        CancellationToken cancellationToken)
    {
        using var lease = await _projectWrites.AcquireAsync(projectId, cancellationToken);
        var lookup = await LookupViewAsync(projectId, viewId, cancellationToken);
        return lookup switch
        {
            DirectoryView existing => MapViewWrite(
                await engine.UpdateDocumentAsync(
                    SystemStore.DashboardDb,
                    ViewsCollection,
                    existing.Id,
                    ViewPayload(projectId, view, existing.CreatedBy, userId),
                    partial: false,
                    cancellationToken),
                view.Name),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DirectoryViewRemoveOutcome> RemoveViewAsync(string projectId, string viewId, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemStore.DashboardDb, ViewsCollection, viewId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => await ClearDefaultIfAsync(projectId, viewId, cancellationToken),
            DocumentNotFound => ViewNotFound(),
            CollectionNotFound => ViewNotFound(),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DirectoryViewRemoveOutcome> ClearDefaultIfAsync(string projectId, string viewId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.DashboardDb, DefaultsCollection, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, ViewField), viewId, StringComparison.Ordinal) =>
                await engine.DeleteDocumentAsync(SystemStore.DashboardDb, DefaultsCollection, projectId, cancellationToken) switch
                {
                    DocumentDeleted => new DirectoryViewRemoved(viewId),
                    DocumentNotFound => new DirectoryViewRemoved(viewId),
                    CollectionNotFound => new DirectoryViewRemoved(viewId),
                    ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                    StorageFailure s => new SystemStorageError(s.Detail),
                },
            StoredDocument => new DirectoryViewRemoved(viewId),
            DocumentNotFound => new DirectoryViewRemoved(viewId),
            CollectionNotFound => new DirectoryViewRemoved(viewId),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DirectoryDefaultOutcome> SaveDefaultAsync(
        string projectId,
        string viewId,
        string userId,
        CancellationToken cancellationToken)
    {
        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [ProjectField] = projectId,
            [ViewField] = viewId,
            [UpdatedByField] = userId,
        });
        var written = await WriteWithSchemaAsync(
            SystemStore.DashboardDb,
            Shared,
            () => engine.UpsertDocumentAsync(SystemStore.DashboardDb, DefaultsCollection, projectId, payload, cancellationToken),
            cancellationToken);
        return written switch
        {
            StoredDocument => new DirectoryViewDefault(projectId, viewId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound nf => new SystemStorageError(nf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DirectoryViewLookupOutcome> LookupViewAsync(string projectId, string viewId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(viewId))
        {
            return ViewNotFound();
        }

        var found = await engine.GetDocumentAsync(SystemStore.DashboardDb, ViewsCollection, viewId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, ProjectField), projectId, StringComparison.Ordinal) => ToView(doc),
            StoredDocument => ViewNotFound(),
            DocumentNotFound => ViewNotFound(),
            CollectionNotFound => ViewNotFound(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DirectoryViewSaveOutcome MapViewWrite(WriteDocumentOutcome written, string name) => written switch
    {
        StoredDocument doc => ToView(doc),
        UniqueConstraintFailure => new SystemConflict($"A view named '{name}' already exists in this project."),
        EngineValidationFailure v => new SystemValidation(v.Message),
        DocumentNotFound => ViewNotFound(),
        CollectionNotFound nf => new SystemStorageError(nf.Name),
        ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
        StorageFailure s => new SystemStorageError(s.Detail),
    };

    private async ValueTask<WriteDocumentOutcome> WriteWithSchemaAsync(
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> schema,
        Func<ValueTask<WriteDocumentOutcome>> write,
        CancellationToken cancellationToken)
    {
        var first = await write();
        return first switch
        {
            CollectionNotFound => await EnsureSchemaAsync(databaseKey, schema, cancellationToken) switch
            {
                DashboardSchemaReady => await write(),
                SystemStorageError s => new StorageFailure(s.Message),
            },
            StoredDocument => first,
            DocumentNotFound => first,
            EngineValidationFailure => first,
            UniqueConstraintFailure => first,
            ForeignKeyFailure => first,
            StorageFailure => first,
        };
    }

    private async ValueTask<DashboardSchemaOutcome> EnsureSchemaAsync(
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> schema,
        CancellationToken cancellationToken)
    {
        foreach (var request in schema)
        {
            var created = await engine.CreateCollectionAsync(databaseKey, request, cancellationToken);
            SystemStorageError? failure = created switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } error)
            {
                return error;
            }
        }

        return new DashboardSchemaReady();
    }

    private static JsonElement ViewPayload(string projectId, ValidatedView view, string createdBy, string updatedBy)
    {
        var values = FilterValues(view.Filter);
        values[ProjectField] = projectId;
        values[NameField] = view.Name;
        values[CreatedByField] = createdBy;
        values[UpdatedByField] = updatedBy;
        return SystemDocuments.BuildJson(values);
    }

    private static DirectoryView ToView(StoredDocument doc) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, ProjectField),
            SystemDocuments.ReadRequiredString(doc, NameField),
            ToFilter(doc),
            SystemDocuments.ReadRequiredString(doc, CreatedByField),
            doc.CreatedAt,
            doc.UpdatedAt);

    private static DirectoryViewFilter ToFilter(StoredDocument doc) =>
        new(
            SystemDocuments.ReadString(doc, SearchField),
            SystemDocuments.ReadString(doc, TenantField),
            SystemDocuments.ReadString(doc, EnvironmentField),
            SystemDocuments.ReadString(doc, ServiceField));

    private static SystemNotFound ViewNotFound() => new("Saved view not found.");

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));
}
