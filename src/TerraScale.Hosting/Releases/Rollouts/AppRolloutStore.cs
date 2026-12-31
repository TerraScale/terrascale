using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutStore(DocumentEngine engine, HostingDatabase database)
{
    private const string KeyedField = "keyed_previews";
    private const string PendingField = "preview_data";
    public const string PreviewsField = "previews";
    public const string RolloutField = "rollout";
    public const string RollbackGuardField = "rollback_guard";
    public const string TenantPinsField = "tenant_pins";

    private const int MaxListedApps = 1000;
    private const int ScanPageSize = 200;

    public static FieldDefinition[] ExtraFields { get; } =
    [
        new FieldDefinition(KeyedField, FieldType.Json),
        new FieldDefinition(PendingField, FieldType.Json),
        new FieldDefinition(PreviewsField, FieldType.Json),
        new FieldDefinition(RolloutField, FieldType.Json),
        new FieldDefinition(RollbackGuardField, FieldType.Json),
        new FieldDefinition(TenantPinsField, FieldType.Json),
    ];

    public static async ValueTask<HostingResult> EnsureSchemaAsync(
        DocumentEngine engine,
        HostingDatabase database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);

        var existing = await engine.GetCollectionAsync(database.DatabaseKey, HostingSchema.Apps, cancellationToken).ConfigureAwait(false);
        var present = existing switch
        {
            CollectionDefinition def => new HashSet<string>(def.Fields.Select(static f => f.Name), StringComparer.Ordinal),
            CollectionNotFound or StorageFailure => null,
        };
        if (present is null)
        {
            return HostingError.Storage();
        }

        for (var i = 0; i < ExtraFields.Length; i++)
        {
            var field = ExtraFields[i];
            if (present.Contains(field.Name))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(database.DatabaseKey, HostingSchema.Apps, field, cancellationToken).ConfigureAwait(false);
            var ok = added switch
            {
                CollectionDefinition => true,
                CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
            };
            if (!ok)
            {
                return HostingError.Storage();
            }
        }

        return new HostingSuccess();
    }

    public ValueTask<HostingResult> EnsureSchemaAsync(CancellationToken cancellationToken) =>
        EnsureSchemaAsync(engine, database, cancellationToken);

    public async ValueTask<AppRolloutRecordResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppRolloutRecordsResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(projectId, HostingJson.Options)),
            Sort: [new SortSpec("name")],
            Limit: MaxListedApps,
            IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken).ConfigureAwait(false) switch
        {
            QueryResponse page => ReadPage(page, projectId),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppRolloutRecordsResult> ListActiveAsync(CancellationToken cancellationToken)
    {
        var results = new List<AppRolloutRecord>();
        string? cursor = null;

        do
        {
            var query = new QueryRequest(
                Where: null,
                Sort: [new SortSpec("id")],
                Limit: ScanPageSize,
                Cursor: cursor,
                IncludeTotal: false);
            var response = await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken).ConfigureAwait(false);
            if (response is not QueryResponse page)
            {
                return HostingError.Storage();
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                if (ReadAnyProject(page.Items[i]) is { } record
                    && (record.Previews.Count > 0 || record.Pending is { Count: > 0 }
                        || record.Rollout is not null
                        || record.RollbackGuard is not null
                        || record.TenantPins is { Pins.Count: > 0 }))
                {
                    results.Add(record);
                }
            }

            cursor = page.Items.Count == ScanPageSize ? page.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return results;
    }

    public async ValueTask<AppRolloutRecordResult> InsertNewAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> releases,
        AppRollbackGuardState? rollbackGuard,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(releases);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !ValidReleases(releases))
        {
            return HostingError.Invalid("Invalid application or release metadata.");
        }

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["project_id"] = key.ProjectId,
            ["name"] = key.Name,
            ["releases"] = SerializeReleases(releases),
        };
        if (rollbackGuard is not null)
        {
            fields[RollbackGuardField] = JsonSerializer.SerializeToElement(rollbackGuard, HostingJson.Options);
        }

        var payload = JsonSerializer.SerializeToElement(fields, HostingJson.Options);
        return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.Apps, payload, key.Id, cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppRolloutRecordResult> SaveConditionalAsync(
        AppKey key,
        DateTimeOffset expectedUpdatedAt,
        IReadOnlyList<AppReleaseRecord>? releases,
        IReadOnlyList<AppPreviewRecord>? previews,
        bool updatePreviews,
        AppRolloutState? rollout,
        bool updateRollout,
        AppRollbackGuardState? rollbackGuard,
        bool updateRollbackGuard,
        CancellationToken cancellationToken,
        AppTenantPinsState? tenantPins = null,
        bool updateTenantPins = false,
        IReadOnlyList<PreviewDataSet>? pending = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (releases is not null && !ValidReleases(releases))
        {
            return HostingError.Invalid("Invalid release metadata.");
        }

        if (updatePreviews && previews is not null && previews.Count > AppRolloutLimits.MaxPreviews)
        {
            return new HostingError(409, "preview_limit", $"An app can keep at most {AppRolloutLimits.MaxPreviews} previews.");
        }

        if (updateTenantPins && tenantPins is not null && tenantPins.Pins.Count > AppRolloutLimits.MaxTenantPins)
        {
            return new HostingError(409, "tenant_pin_limit", $"An app can keep at most {AppRolloutLimits.MaxTenantPins} tenant pins.");
        }

        var fields = new Dictionary<string, object?>(5, StringComparer.Ordinal);
        if (releases is not null)
        {
            fields["releases"] = SerializeReleases(releases);
        }

        if (updatePreviews)
        {
            fields[PreviewsField] = JsonSerializer.SerializeToElement(previews?.Where(p => p.Key is null) ?? [], HostingJson.Options);
            fields[KeyedField] = JsonSerializer.SerializeToElement(previews?.Where(p => p.Key is not null) ?? [], HostingJson.Options);
        }

        if (pending is not null)
        {
            fields[PendingField] = JsonSerializer.SerializeToElement(pending, HostingJson.Options);
        }

        if (updateRollout)
        {
            fields[RolloutField] = rollout is not null
                ? JsonSerializer.SerializeToElement(rollout, HostingJson.Options)
                : null;
        }

        if (updateRollbackGuard)
        {
            fields[RollbackGuardField] = rollbackGuard is not null
                ? JsonSerializer.SerializeToElement(rollbackGuard, HostingJson.Options)
                : null;
        }

        if (updateTenantPins)
        {
            fields[TenantPinsField] = tenantPins is { Pins.Count: > 0 }
                ? JsonSerializer.SerializeToElement(tenantPins, HostingJson.Options)
                : null;
        }

        if (fields.Count == 0)
        {
            return await GetAsync(key, cancellationToken).ConfigureAwait(false);
        }

        var payload = JsonSerializer.SerializeToElement(fields, HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.Apps,
            key.Id,
            payload,
            partial: true,
            expectedUpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static JsonElement SerializeReleases(IReadOnlyList<AppReleaseRecord> releases)
    {
        var items = new JsonElement[releases.Count];
        for (var i = 0; i < releases.Count; i++)
        {
            var release = releases[i];
            items[i] = release.NeedsRedeploy && release.LegacyRaw is { } raw
                ? raw
                : JsonSerializer.SerializeToElement(release, HostingJson.Options);
        }

        return JsonSerializer.SerializeToElement(items, HostingJson.Options);
    }
}
