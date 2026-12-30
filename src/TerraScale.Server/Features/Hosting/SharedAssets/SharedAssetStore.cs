using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

public sealed class SharedAssetStore(DocumentEngine engine, HostingDatabase database)
{
    public const string Collection = "hosted_asset_bundles";
    private const int ScanPageSize = 200;

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 32),
                new FieldDefinition("versions", FieldType.Json, Required: true),
            ],
            [new IndexDefinition("hosted_asset_bundles_project_name", ["project_id", "name"], Unique: true)]);

    public async ValueTask<SharedAssetBundleRecordsResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return SharedAssetErrors.Invalid("Invalid project ID.");
        }

        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(projectId, HostingJson.Options)),
            Sort: [new SortSpec("name")],
            Limit: SharedAssetLimits.MaxBundlesPerProject,
            IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, Collection, query, cancellationToken).ConfigureAwait(false) switch
        {
            QueryResponse page => ReadPage(page, projectId),
            CollectionNotFound or EngineValidationFailure or StorageFailure => SharedAssetErrors.Storage(),
        };
    }

    public async ValueTask<SharedAssetBundleRecordsResult> ListAllAsync(CancellationToken cancellationToken)
    {
        var items = new List<SharedAssetBundleRecord>();
        string? cursor = null;
        do
        {
            var query = new QueryRequest(
                Where: null,
                Sort: [new SortSpec("id")],
                Limit: ScanPageSize,
                Cursor: cursor,
                IncludeTotal: false);

            var outcome = await engine.QueryAsync(database.DatabaseKey, Collection, query, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case QueryResponse page:
                    for (var i = 0; i < page.Items.Count; i++)
                    {
                        var doc = page.Items[i];
                        if (Read(doc) is { } record)
                        {
                            items.Add(record);
                        }
                    }

                    cursor = page.Items.Count == ScanPageSize ? page.NextCursor : null;
                    break;
                case CollectionNotFound:
                    return new SharedAssetBundleRecords(items);
                case EngineValidationFailure or StorageFailure:
                    return SharedAssetErrors.Storage();
            }
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return new SharedAssetBundleRecords(items);
    }

    public async ValueTask<SharedAssetBundleRecordResult> GetAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!SharedAssetBlobs.IsValidKey(key))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle key.");
        }

        return await engine.GetDocumentAsync(database.DatabaseKey, Collection, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound => SharedAssetErrors.NotFound(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => SharedAssetErrors.Storage(),
        };
    }

    public async ValueTask<SharedAssetBundleRecordResult> SaveAsync(
        SharedAssetBundleKey key,
        IReadOnlyList<SharedAssetVersionRecord> versions,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(versions);
        if (!SharedAssetBlobs.IsValidKey(key) || !ValidVersions(versions))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle metadata.");
        }

        var serializedVersions = JsonSerializer.SerializeToElement(versions, HostingJson.Options);
        if (expectedUpdatedAt is null)
        {
            var payload = JsonSerializer.SerializeToElement(
                new { project_id = key.ProjectId, name = key.Name, versions = serializedVersions },
                HostingJson.Options);
            return await engine.InsertDocumentAsync(database.DatabaseKey, Collection, payload, key.Id, cancellationToken).ConfigureAwait(false) switch
            {
                StoredDocument document => ReadRecord(document, key),
                UniqueConstraintFailure => SharedAssetErrors.Conflict(),
                ForeignKeyFailure => SharedAssetErrors.NotFound(),
                CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => SharedAssetErrors.Storage(),
            };
        }

        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            key.Id,
            JsonSerializer.SerializeToElement(new { versions = serializedVersions }, HostingJson.Options),
            partial: true,
            expectedUpdatedAt.Value.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => SharedAssetErrors.Conflict(),
            ForeignKeyFailure => SharedAssetErrors.NotFound(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => SharedAssetErrors.Storage(),
        };
    }

    public async ValueTask<HostingResult> DeleteAsync(SharedAssetBundleRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!SharedAssetBlobs.IsValidKey(record.Key))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle key.");
        }

        return await engine.DeleteDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            record.Key.Id,
            record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false) switch
        {
            DocumentDeleted => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed => SharedAssetErrors.Conflict(),
            CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => SharedAssetErrors.Storage(),
        };
    }

    private static SharedAssetBundleRecordsResult ReadPage(QueryResponse page, string projectId)
    {
        var items = new List<SharedAssetBundleRecord>(page.Items.Count);
        for (var i = 0; i < page.Items.Count; i++)
        {
            var record = Read(page.Items[i]);
            if (record is null || !string.Equals(record.Key.ProjectId, projectId, StringComparison.Ordinal))
            {
                return SharedAssetErrors.Storage();
            }

            items.Add(record);
        }

        return new SharedAssetBundleRecords(items);
    }

    private static SharedAssetBundleRecordResult ReadRecord(StoredDocument document, SharedAssetBundleKey key) =>
        Read(document) is { } record && record.Key == key ? record : SharedAssetErrors.Storage();

    private static SharedAssetBundleRecord? Read(StoredDocument document)
    {
        if (!document.Data.TryGetValue("project_id", out var projectEl) || projectEl.ValueKind != JsonValueKind.String
            || projectEl.GetString() is not { } projectId || !Identifiers.IsValidDocumentId(projectId)
            || !document.Data.TryGetValue("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
            || nameEl.GetString() is not { } bundleName || !AppOrigins.IsValidName(bundleName)
            || !document.Data.TryGetValue("versions", out var versionsEl) || versionsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var key = new SharedAssetBundleKey(projectId, bundleName);
        if (document.Id != key.Id || document.UpdatedAt == default)
        {
            return null;
        }

        var count = versionsEl.GetArrayLength();
        if (count is < 1 or > SharedAssetLimits.MaxVersions)
        {
            return null;
        }

        var versions = new SharedAssetVersionRecord[count];
        var fullSet = new HashSet<string>(StringComparer.Ordinal);
        var shortSet = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in versionsEl.EnumerateArray())
        {
            var parsed = ReadVersion(item);
            if (parsed is null || !fullSet.Add(parsed.Version) || !shortSet.Add(parsed.ShortVersion))
            {
                return null;
            }

            versions[index++] = parsed;
        }

        return new SharedAssetBundleRecord(key, versions, document.UpdatedAt);
    }

    private static SharedAssetVersionRecord? ReadVersion(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!item.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String
            || versionEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
            || !item.TryGetProperty("createdAt", out var createdAtEl) || createdAtEl.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(createdAtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt)
            || createdAt == default
            || !item.TryGetProperty("assetIndexSha256", out var indexEl) || indexEl.ValueKind != JsonValueKind.String
            || indexEl.GetString() is not { } assetIndexSha || !AppOrigins.IsValidVersion(assetIndexSha)
            || !item.TryGetProperty("assetCount", out var countEl) || countEl.ValueKind != JsonValueKind.Number
            || !countEl.TryGetInt32(out var assetCount) || assetCount is < 0 or > SharedAssetLimits.MaxAssets
            || !item.TryGetProperty("assetBytes", out var bytesEl) || bytesEl.ValueKind != JsonValueKind.Number
            || !bytesEl.TryGetInt64(out var assetBytes) || assetBytes < 0 || assetBytes > SharedAssetLimits.MaxBundleBytes)
        {
            return null;
        }

        return new SharedAssetVersionRecord(version, createdAt, assetIndexSha, assetCount, assetBytes);
    }

    private static bool ValidVersions(IReadOnlyList<SharedAssetVersionRecord> versions)
    {
        if (versions.Count is < 1 or > SharedAssetLimits.MaxVersions)
        {
            return false;
        }

        var fullSet = new HashSet<string>(StringComparer.Ordinal);
        var shortSet = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            if (v is null
                || !AppOrigins.IsValidVersion(v.Version)
                || v.CreatedAt == default
                || !AppOrigins.IsValidVersion(v.AssetIndexSha256)
                || v.AssetCount is < 0 or > SharedAssetLimits.MaxAssets
                || v.AssetBytes < 0 || v.AssetBytes > SharedAssetLimits.MaxBundleBytes
                || !fullSet.Add(v.Version)
                || !shortSet.Add(v.ShortVersion))
            {
                return false;
            }
        }

        return true;
    }
}
