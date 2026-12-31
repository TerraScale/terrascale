using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed record TenantRecord(
    string Id,
    string Type,
    string ExternalId,
    string DisplayName,
    IReadOnlyDictionary<string, string> Attributes);

public sealed record TenantDatabaseReservation(
    string Id,
    string TenantId,
    string Name,
    TenantDatabaseSpec Spec,
    IReadOnlyList<string> Regions,
    string State);

public sealed record TenantRename(string TenantId, string PreviousName, string DisplayName);

public sealed record TenantReservationCommitted(TenantInfo? Tenant, IReadOnlyList<DatabaseInfo> Databases);

public readonly union TenancySettingsReadOutcome(TenancySettings, SystemStorageError);

public readonly union TenancySettingsWriteOutcome(TenancySettings, SystemConflict, SystemStorageError);

public readonly union TenantLookupOutcome(TenantInfo, SystemNotFound, SystemStorageError);

public readonly union TenantPageOutcome(TenantListResponse, SystemValidation, SystemStorageError);

public readonly union SchemaTemplateCheckOutcome(bool, SystemStorageError);

public readonly union TenantReservationOutcome(TenantReservationCommitted, SystemConflict, SystemValidation, SystemStorageError);

public sealed partial class SystemStore
{
    private readonly union RestoreEpochClearOutcome(bool, SystemStorageError);

    internal const string TenantsCol = "tenants";
    internal const string TenancySettingsCol = "tenancy_settings";
    internal const string SchemaTemplatesCol = "schema_templates";
    internal const string TenantReadyState = "ready";
    internal const string TenantPendingState = "pending";

    private const string TenancySettingsField = "settings";
    private const string TenantSearchField = "search_name";
    private const string TenantAttributesField = "attributes";

    internal static TenancySettings DefaultTenancySettings { get; } = new(false, []);

    internal async ValueTask<StartupOutcome> EnsureTenancySchemaAsync(CancellationToken cancellationToken)
    {
        var settings = await EnsureTenancyCollectionAsync(
            new CreateCollectionRequest(
                TenancySettingsCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("project_id", FieldType.Ref, Required: true, Unique: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition(TenancySettingsField, FieldType.Json, Required: true),
                ]),
            cancellationToken);
        var ready = settings switch
        {
            StartupReady => await EnsureUsedTenantIdsAsync(cancellationToken),
            StartupFailed failed => failed,
        };
        return ready switch
        {
            StartupReady => await EnsureTenancyCollectionAsync(
                new CreateCollectionRequest(
                    TenantsCol,
                    CollectionMode.Schema,
                    [
                        new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                        new FieldDefinition("type", FieldType.Text, Required: true),
                        new FieldDefinition("external_id", FieldType.Text, Required: true),
                        new FieldDefinition("display_name", FieldType.Text, Required: true),
                        new FieldDefinition(TenantSearchField, FieldType.Text, Required: true),
                        new FieldDefinition(TenantAttributesField, FieldType.Json),
                    ],
                    [
                        new IndexDefinition("tenant_identity", ["project_id", "type", "external_id"], Unique: true),
                        new IndexDefinition("tenant_project_name", ["project_id", TenantSearchField]),
                        new IndexDefinition("tenant_type_name", ["project_id", "type", TenantSearchField]),
                        new IndexDefinition("tenant_external", ["project_id", "external_id"]),
                    ]),
                cancellationToken),
            StartupFailed failed => failed,
        };
    }

    private async ValueTask<StartupOutcome> EnsureTenancyCollectionAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemDb, request, cancellationToken);
        return outcome switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionAlreadyExists => new StartupReady(),
            EngineValidationFailure v => new StartupFailed("tenancy", $"Schema for '{request.Name}' is invalid: {v.Message}"),
            StorageFailure s => new StartupFailed("tenancy", $"Storage for '{request.Name}' failed: {s.Detail}"),
        };
    }

    internal async ValueTask<TenancySettingsReadOutcome> GetTenancySettingsAsync(string projectId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, TenancySettingsCol, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => ReadTenancySettings(doc),
            DocumentNotFound => DefaultTenancySettings,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<TenancySettingsWriteOutcome> SaveTenancySettingsAsync(string projectId, TenancySettings settings, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            [TenancySettingsField] = settings,
        });
        var saved = await engine.UpsertDocumentAsync(SystemDb, TenancySettingsCol, projectId, payload, cancellationToken);
        return saved switch
        {
            StoredDocument doc => ReadTenancySettings(doc) switch
            {
                TenancySettings stored => stored,
                SystemStorageError error => error,
            },
            ForeignKeyFailure => new SystemConflict("The project no longer exists."),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal ValueTask<TenantLookupOutcome> GetTenantAsync(string projectId, string tenantId, CancellationToken cancellationToken) =>
        GetTenantAsync(projectId, tenantId, includeDatabaseCount: false, cancellationToken);

    internal async ValueTask<TenantLookupOutcome> GetTenantAsync(
        string projectId,
        string tenantId,
        bool includeDatabaseCount,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return new SystemNotFound($"Tenant '{tenantId}' not found.");
        }

        var found = await engine.GetDocumentAsync(SystemDb, TenantsCol, tenantId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "project_id"), projectId, StringComparison.Ordinal) =>
                includeDatabaseCount
                    ? await AttachSingleTenantDatabaseCountAsync(projectId, doc, cancellationToken)
                    : ToTenantInfo(doc),
            StoredDocument => new SystemNotFound($"Tenant '{tenantId}' not found."),
            DocumentNotFound => new SystemNotFound($"Tenant '{tenantId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<TenantLookupOutcome> AttachSingleTenantDatabaseCountAsync(
        string projectId,
        StoredDocument doc,
        CancellationToken cancellationToken)
    {
        var counted = await engine.CountDocumentsAsync(
            SystemDb,
            DatabasesCol,
            new FilterNode(
                FilterOperator.And,
                Children:
                [
                    EqFilter("project_id", projectId),
                    EqFilter("tenant_id", doc.Id),
                ]),
            cancellationToken);
        return counted switch
        {
            long total => ToTenantInfo(doc, total),
            CollectionNotFound => ToTenantInfo(doc, 0L),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<DatabaseLookupOutcome> GetDatabaseByIdAsync(string projectId, string databaseId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, DatabasesCol, databaseId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "project_id"), projectId, StringComparison.Ordinal) => ToDatabaseInfo(doc),
            StoredDocument => new SystemNotFound($"Database '{databaseId}' not found."),
            DocumentNotFound => new SystemNotFound($"Database '{databaseId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<SchemaTemplateCheckOutcome> SchemaTemplateExistsAsync(
        string projectId,
        string name,
        int version,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
                new FilterNode(FilterOperator.Eq, "version", ToNumberElement(version)),
            ]);
        var counted = await engine.CountDocumentsAsync(SystemDb, SchemaTemplatesCol, filter, cancellationToken);
        return counted switch
        {
            long count => count > 0,
            CollectionNotFound => false,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<TenantReservationOutcome> CommitTenantReservationAsync(
        string projectId,
        TenantRecord? tenant,
        TenantRename? rename,
        IReadOnlyList<TenantDatabaseReservation> databases,
        CancellationToken cancellationToken)
    {
        List<TransactionOperation> operations = [];
        if (tenant is { } created)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Create, TenantsCol, created.Id, TenantPayload(projectId, created)));
        }

        if (rename is { } renamed)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Update, TenantsCol, renamed.TenantId, BuildJson(new Dictionary<string, object?>
            {
                ["display_name"] = renamed.DisplayName,
                [TenantSearchField] = TenantSearchKey(renamed.DisplayName),
            })));
        }

        foreach (var database in databases)
        {
            if (database.Name.Trim().StartsWith("fork_", StringComparison.Ordinal))
            {
                return new SystemValidation("Names starting with fork_ are reserved. Choose another name.");
            }
            if (await engine.SettleOwnDeleteAsync(ProjectDbKey(projectId, database.Name), cancellationToken) is { } unsettled)
            {
                return new SystemStorageError(unsettled.Detail);
            }

            var cleared = await ClearRestoreEpochAsync(ProjectDbKey(projectId, database.Name), cancellationToken);
            if (cleared is SystemStorageError failure)
            {
                return failure;
            }

            operations.Add(new TransactionOperation(TransactionOpKind.Create, DatabasesCol, database.Id, ReservationPayload(projectId, database)));
        }

        if (operations.Count == 0)
        {
            return new TenantReservationCommitted(null, []);
        }

        var committed = await engine.ExecuteTransactionAsync(SystemDb, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse response => ToReservation(response),
            UniqueConstraintFailure => new SystemConflict("A tenant or tenant database with the same identity already exists."),
            ForeignKeyFailure => new SystemConflict("The project no longer exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<RestoreEpochClearOutcome> ClearRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemDb, Features.Backups.BackupStore.RestoreEpochsCollection, databaseKey, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static TenantReservationOutcome ToReservation(TransactionResponse response)
    {
        TenantInfo? tenant = null;
        List<DatabaseInfo> databases = [];
        foreach (var result in response.Results)
        {
            if (result.Document is not { } doc)
            {
                return new SystemStorageError($"Transaction result for '{result.Collection}/{result.Id}' carried no document.");
            }

            if (string.Equals(result.Collection, TenantsCol, StringComparison.Ordinal))
            {
                tenant = ToTenantInfo(doc);
            }
            else
            {
                databases.Add(ToDatabaseInfo(doc));
            }
        }

        return new TenantReservationCommitted(tenant, databases);
    }

    private static JsonElement TenantPayload(string projectId, TenantRecord tenant) =>
        BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["type"] = tenant.Type,
            ["external_id"] = tenant.ExternalId,
            ["display_name"] = tenant.DisplayName,
            [TenantSearchField] = TenantSearchKey(tenant.DisplayName),
            [TenantAttributesField] = tenant.Attributes,
        });

    private static JsonElement ReservationPayload(string projectId, TenantDatabaseReservation database)
    {
        var data = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = database.Name,
            [RegionsField] = database.Regions,
            ["tenant_id"] = database.TenantId,
            ["tenant_name"] = database.Spec.Name,
            ["tenant_environment"] = database.Spec.Environment,
            ["tenant_service"] = database.Spec.Service,
            ["tenant_template"] = database.Spec.Template,
            ["tenant_version"] = database.Spec.Version,
            ["tenant_state"] = database.State,
            [UseField] = DatabaseUse.Unused,
        };
        if (database.Spec.IsRegional)
        {
            data[ConsistencyField] = Features.Consistency.DatabaseConsistency.Regional;
        }

        return BuildJson(data);
    }

    internal static string TenantSearchKey(string value) => value.Trim().ToLowerInvariant();

    private static TenancySettingsReadOutcome ReadTenancySettings(StoredDocument doc) =>
        doc.Data.TryGetValue(TenancySettingsField, out var element)
        && element.ValueKind == JsonValueKind.Object
        && element.Deserialize<TenancySettings>(ServerJson.Options) is { } settings
            ? settings
            : new SystemStorageError($"Tenancy settings for project '{doc.Id}' are unreadable.");

    private static TenantInfo ToTenantInfo(StoredDocument doc, long? databaseCount = null) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "type"),
            GetString(doc, "external_id"),
            GetString(doc, "display_name"),
            ReadAttributes(doc),
            doc.CreatedAt,
            databaseCount);

    private static SortedDictionary<string, string> ReadAttributes(StoredDocument doc)
    {
        var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (doc.Data.TryGetValue(TenantAttributesField, out var element) && element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value)
                {
                    attributes[property.Name] = value;
                }
            }
        }

        return attributes;
    }

    private static JsonElement ToNumberElement(int value)
    {
        using var doc = JsonDocument.Parse(value.ToString(CultureInfo.InvariantCulture));
        return doc.RootElement.Clone();
    }
}
