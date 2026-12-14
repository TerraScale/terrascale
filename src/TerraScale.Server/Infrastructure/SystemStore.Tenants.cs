using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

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

public sealed record TenantReservationCommitted(TenantInfo? Tenant, IReadOnlyList<DatabaseInfo> Databases);

public readonly union TenancySettingsReadOutcome(TenancySettings, SystemStorageError);

public readonly union TenancySettingsWriteOutcome(TenancySettings, SystemConflict, SystemStorageError);

public readonly union TenantLookupOutcome(TenantInfo, SystemNotFound, SystemStorageError);

public readonly union TenantPageOutcome(TenantListResponse, SystemValidation, SystemStorageError);

public readonly union SchemaTemplateCheckOutcome(bool, SystemStorageError);

public readonly union TenantReservationOutcome(TenantReservationCommitted, SystemConflict, SystemValidation, SystemStorageError);

internal readonly record struct DecodedTenantCursor(string SearchName, string Id);

internal readonly union TenantCursorOutcome(DecodedTenantCursor, SystemValidation);

internal static class TenantDirectoryCursorCodec
{
    private const int CurrentVersion = 1;
    private const int MaxCursorLength = 2048;
    private const int MaxKeyValueLength = 128;

    internal static string Encode(string searchName, string id)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v"u8, CurrentVersion);
            writer.WriteString("s"u8, searchName);
            writer.WriteString("i"u8, id);
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    internal static TenantCursorOutcome Decode(string rawCursor)
    {
        if (rawCursor.Length is 0 or > MaxCursorLength || !Base64Url.IsValid(rawCursor))
        {
            return new SystemValidation("cursor is invalid.");
        }

        var maxDecoded = Base64Url.GetMaxDecodedLength(rawCursor.Length);
        byte[]? rented = null;
        Span<byte> decoded = maxDecoded <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxDecoded));
        try
        {
            if (!Base64Url.TryDecodeFromChars(rawCursor, decoded, out var written))
            {
                return new SystemValidation("cursor is invalid.");
            }

            JsonElement root;
            try
            {
                var reader = new Utf8JsonReader(decoded[..written]);
                root = JsonElement.ParseValue(ref reader);
                if (reader.Read())
                {
                    return new SystemValidation("cursor is invalid.");
                }
            }
            catch (JsonException)
            {
                return new SystemValidation("cursor is invalid.");
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionValue)
                || versionValue != CurrentVersion
                || !root.TryGetProperty("s", out var searchElement)
                || searchElement.ValueKind != JsonValueKind.String
                || searchElement.GetString() is not { Length: > 0 and <= MaxKeyValueLength } searchName
                || !root.TryGetProperty("i", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || idElement.GetString() is not { Length: > 0 and <= MaxKeyValueLength } id)
            {
                return new SystemValidation("cursor is invalid.");
            }

            return new DecodedTenantCursor(searchName, id);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

public sealed partial class SystemStore
{
    private readonly union RestoreEpochClearOutcome(bool, SystemStorageError);

    private readonly union TenantDocsOutcome(IReadOnlyList<StoredDocument>, SystemValidation, SystemStorageError);

    internal const string TenantsCol = "tenants";
    internal const string TenancySettingsCol = "tenancy_settings";
    internal const string SchemaTemplatesCol = "schema_templates";
    internal const string TenantReadyState = "ready";
    internal const string TenantPendingState = "pending";

    private const string TenancySettingsField = "settings";
    private const string TenantSearchField = "search_name";
    private const string TenantAttributesField = "attributes";
    private const int ExternalIdMatchLimit = 100;

    private static readonly SortSpec[] TenantDirectorySort =
    [
        new(TenantSearchField),
        new("id"),
    ];

    private static readonly SortSpec[] TenantExternalIdSort =
    [
        new("id"),
    ];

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
        return settings switch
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

    internal async ValueTask<TenantLookupOutcome> GetTenantAsync(string projectId, string tenantId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return new SystemNotFound($"Tenant '{tenantId}' not found.");
        }

        var found = await engine.GetDocumentAsync(SystemDb, TenantsCol, tenantId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "project_id"), projectId, StringComparison.Ordinal) => ToTenantInfo(doc),
            StoredDocument => new SystemNotFound($"Tenant '{tenantId}' not found."),
            DocumentNotFound => new SystemNotFound($"Tenant '{tenantId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal ValueTask<TenantPageOutcome> ListTenantsAsync(
        string projectId,
        string? search,
        string? type,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 999)
        {
            return ValueTask.FromResult<TenantPageOutcome>(new SystemValidation("limit is out of range."));
        }

        if (cursor is { Length: > 0 } rawCursor)
        {
            return TenantDirectoryCursorCodec.Decode(rawCursor) switch
            {
                SystemValidation invalid => ValueTask.FromResult<TenantPageOutcome>(invalid),
                DecodedTenantCursor decoded => ExecuteListTenantsAsync(projectId, search, type, limit, decoded, cancellationToken),
            };
        }

        return ExecuteListTenantsAsync(projectId, search, type, limit, null, cancellationToken);
    }

    private ValueTask<TenantPageOutcome> ExecuteListTenantsAsync(
        string projectId,
        string? search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        CancellationToken cancellationToken) =>
        search is { Length: > 0 }
            ? SearchTenantsIndexedAsync(projectId, search, type, limit, after, cancellationToken)
            : ListTenantsBrowseAsync(projectId, type, limit, after, cancellationToken);

    private async ValueTask<TenantPageOutcome> ListTenantsBrowseAsync(
        string projectId,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        CancellationToken cancellationToken)
    {
        List<FilterNode> filters = [EqFilter("project_id", projectId)];
        if (type is { Length: > 0 })
        {
            filters.Add(EqFilter("type", type));
        }

        if (after is { } cursor)
        {
            filters.Add(GteFilter(TenantSearchField, cursor.SearchName));
            filters.Add(KeysetAfter2(TenantSearchField, cursor.SearchName, "id", cursor.Id));
        }

        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: filters),
            Sort: TenantDirectorySort,
            Limit: limit + 1,
            IncludeTotal: false);
        var res = await QueryTenantDocsAsync(query, cancellationToken);
        return res switch
        {
            IReadOnlyList<StoredDocument> docs => BuildTenantPage(docs, limit),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantPageOutcome> SearchTenantsIndexedAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        CancellationToken cancellationToken)
    {
        var prefix = TenantSearchKey(search);
        var prefixUpper = prefix + DirectoryPrefixBound;

        if (after is { } skipCheck && CompareBinary(skipCheck.SearchName, prefixUpper) > 0)
        {
            return await MergeExternalMatchesAsync(projectId, search, type, limit, after, [], cancellationToken);
        }

        List<FilterNode> prefixFilters = [EqFilter("project_id", projectId)];
        if (type is { Length: > 0 })
        {
            prefixFilters.Add(EqFilter("type", type));
        }

        if (after is { } cursor && CompareBinary(cursor.SearchName, prefix) >= 0)
        {
            prefixFilters.Add(GteFilter(TenantSearchField, cursor.SearchName));
            prefixFilters.Add(LteFilter(TenantSearchField, prefixUpper));
            prefixFilters.Add(KeysetAfter2(TenantSearchField, cursor.SearchName, "id", cursor.Id));
        }
        else
        {
            prefixFilters.Add(GteFilter(TenantSearchField, prefix));
            prefixFilters.Add(LteFilter(TenantSearchField, prefixUpper));
        }

        var prefixOutcome = await QueryTenantDocsAsync(
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: prefixFilters),
                Sort: TenantDirectorySort,
                Limit: limit + 1,
                IncludeTotal: false),
            cancellationToken);

        return prefixOutcome switch
        {
            IReadOnlyList<StoredDocument> docs => await MergeExternalMatchesAsync(projectId, search, type, limit, after, docs, cancellationToken),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantPageOutcome> MergeExternalMatchesAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        IReadOnlyList<StoredDocument> prefixDocs,
        CancellationToken cancellationToken)
    {
        List<FilterNode> externalFilters = [EqFilter("project_id", projectId)];
        var externalLimit = ExternalIdMatchLimit;
        if (type is { Length: > 0 })
        {
            externalFilters.Add(EqFilter("type", type));
            externalLimit = 1;
        }

        externalFilters.Add(EqFilter("external_id", search));
        var externalOutcome = await QueryTenantDocsAsync(
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: externalFilters),
                Sort: TenantExternalIdSort,
                Limit: externalLimit,
                IncludeTotal: false),
            cancellationToken);
        return externalOutcome switch
        {
            IReadOnlyList<StoredDocument> { Count: 0 } => BuildTenantPage(prefixDocs, limit),
            IReadOnlyList<StoredDocument> docs => MergeTenantSearchPages(prefixDocs, docs, after, limit),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantDocsOutcome> QueryTenantDocsAsync(QueryRequest query, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(SystemDb, TenantsCol, query, cancellationToken);
        return res switch
        {
            QueryResponse page => (TenantDocsOutcome)page.Items,
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static TenantListResponse BuildTenantPage(IReadOnlyList<StoredDocument> docs, int limit)
    {
        var hasMore = docs.Count > limit;
        var count = hasMore ? limit : docs.Count;
        var items = new TenantInfo[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = ToTenantInfo(docs[i]);
        }

        var nextCursor = hasMore && count > 0
            ? TenantDirectoryCursorCodec.Encode(GetString(docs[count - 1], TenantSearchField), docs[count - 1].Id)
            : null;
        return new TenantListResponse(items, nextCursor);
    }

    private static TenantListResponse MergeTenantSearchPages(
        IReadOnlyList<StoredDocument> prefixDocs,
        IReadOnlyList<StoredDocument> externalDocs,
        DecodedTenantCursor? after,
        int limit)
    {
        var seen = new HashSet<string>(prefixDocs.Count + externalDocs.Count, StringComparer.Ordinal);
        var merged = new List<(StoredDocument Doc, string SearchName)>(prefixDocs.Count + externalDocs.Count);
        for (var i = 0; i < prefixDocs.Count; i++)
        {
            var doc = prefixDocs[i];
            if (seen.Add(doc.Id))
            {
                merged.Add((doc, GetString(doc, TenantSearchField)));
            }
        }

        for (var i = 0; i < externalDocs.Count; i++)
        {
            var doc = externalDocs[i];
            var searchName = GetString(doc, TenantSearchField);
            if (after is { } cursor && CompareKey(searchName, doc.Id, cursor.SearchName, cursor.Id) <= 0)
            {
                continue;
            }

            if (seen.Add(doc.Id))
            {
                merged.Add((doc, searchName));
            }
        }

        if (merged.Count > 1)
        {
            merged.Sort(static (a, b) => CompareKey(a.SearchName, a.Doc.Id, b.SearchName, b.Doc.Id));
        }

        var hasMore = merged.Count > limit;
        var count = hasMore ? limit : merged.Count;
        var items = new TenantInfo[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = ToTenantInfo(merged[i].Doc);
        }

        var nextCursor = hasMore && count > 0
            ? TenantDirectoryCursorCodec.Encode(merged[count - 1].SearchName, merged[count - 1].Doc.Id)
            : null;
        return new TenantListResponse(items, nextCursor);
    }

    private static int CompareKey(string searchA, string idA, string searchB, string idB)
    {
        var order = CompareBinary(searchA, searchB);
        return order != 0 ? order : CompareBinary(idA, idB);
    }

    private static int CompareBinary(string a, string b)
    {
        if (Ascii.IsValid(a) && Ascii.IsValid(b))
        {
            return string.CompareOrdinal(a, b);
        }

        var enumA = a.EnumerateRunes();
        var enumB = b.EnumerateRunes();
        while (true)
        {
            var hasA = enumA.MoveNext();
            var hasB = enumB.MoveNext();
            if (!hasA || !hasB)
            {
                return hasA.CompareTo(hasB);
            }

            var diff = enumA.Current.Value.CompareTo(enumB.Current.Value);
            if (diff != 0)
            {
                return diff;
            }
        }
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
        IReadOnlyList<TenantDatabaseReservation> databases,
        CancellationToken cancellationToken)
    {
        List<TransactionOperation> operations = [];
        if (tenant is { } created)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Create, TenantsCol, created.Id, TenantPayload(projectId, created)));
        }

        foreach (var database in databases)
        {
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

    private static JsonElement ReservationPayload(string projectId, TenantDatabaseReservation database) =>
        BuildJson(new Dictionary<string, object?>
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
        });

    internal static string TenantSearchKey(string value) => value.Trim().ToLowerInvariant();

    private static TenancySettingsReadOutcome ReadTenancySettings(StoredDocument doc) =>
        doc.Data.TryGetValue(TenancySettingsField, out var element)
        && element.ValueKind == JsonValueKind.Object
        && element.Deserialize<TenancySettings>(ServerJson.Options) is { } settings
            ? settings
            : new SystemStorageError($"Tenancy settings for project '{doc.Id}' are unreadable.");

    private static TenantInfo ToTenantInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "type"),
            GetString(doc, "external_id"),
            GetString(doc, "display_name"),
            ReadAttributes(doc),
            doc.CreatedAt);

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
