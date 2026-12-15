using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed class AppCatalog(DocumentEngine engine, HostingDatabase database)
{

    public async ValueTask<AppRecordsResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(projectId, HostingJson.Options)),
            Sort: [new SortSpec("name")],
            Limit: HostingLimits.MaxApps,
            IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken) switch
        {
            QueryResponse page => ReadPage(page, projectId),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppPageResult> ListAllAsync(string? cursor, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(Sort: [new SortSpec("id")], Limit: 100, Cursor: cursor, IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken) switch
        {
            QueryResponse page => new AppRecordPage(page.Items
                .Select(document => document.Data.TryGetValue("project_id", out var project) && project.ValueKind == JsonValueKind.String
                    ? Read(document, project.GetString()!) : null)
                .OfType<AppRecord>()
                .ToArray(), page.NextCursor),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppRecordResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppRecordResult> SaveAsync(
        AppKey key,
        IReadOnlyList<AppRelease> releases,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(releases);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !ValidReleases(releases))
        {
            return HostingError.Invalid("Invalid application or release metadata.");
        }

        if (expectedUpdatedAt is null)
        {
            var payload = JsonSerializer.SerializeToElement(new { project_id = key.ProjectId, key.Name, releases }, HostingJson.Options);
            return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.Apps, payload, key.Id, cancellationToken) switch
            {
                StoredDocument document => ReadRecord(document, key),
                UniqueConstraintFailure => HostingError.Conflict(),
                ForeignKeyFailure => HostingError.Missing(),
                CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
            };
        }

        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.Apps,
            key.Id,
            JsonSerializer.SerializeToElement(new { releases }, HostingJson.Options),
            partial: true,
            expectedUpdatedAt.Value.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<HostingResult> DeleteAsync(AppRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!Identifiers.IsValidDocumentId(record.Key.ProjectId) || !AppOrigins.IsValidName(record.Key.Name))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        return await engine.DeleteDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.Apps,
            record.Key.Id,
            record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken) switch
        {
            DocumentDeleted => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed => HostingError.Conflict(),
            CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static AppRecordsResult ReadPage(QueryResponse page, string projectId)
    {
        var records = new List<AppRecord>(page.Items.Count);
        foreach (var document in page.Items)
        {
            if (Read(document, projectId) is not { } record)
            {
                return HostingError.Storage();
            }

            records.Add(record);
        }

        return new AppRecords(records);
    }

    private static AppRecordResult ReadRecord(StoredDocument document, AppKey key) =>
        Read(document, key.ProjectId) is { } record && record.Key == key ? record : HostingError.Storage();

    private static AppRecord? Read(StoredDocument document, string projectId)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(projectId) || !Identifiers.IsValidDocumentId(projectId)
            || !document.Data.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } appName || !AppOrigins.IsValidName(appName)
            || !document.Data.TryGetValue("releases", out var releases) || releases.ValueKind != JsonValueKind.Array
            || releases.GetArrayLength() is < 1 or > HostingLimits.MaxReleases)
        {
            return null;
        }

        var key = new AppKey(projectId, appName);
        if (document.Id != key.Id || document.UpdatedAt == default)
        {
            return null;
        }

        try
        {
            var items = releases.Deserialize<AppRelease[]>(HostingJson.Options);
            return items is not null && ValidReleases(items) ? new AppRecord(key, items, document.UpdatedAt) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidReleases(IReadOnlyList<AppRelease> releases)
    {
        if (releases.Count is < 1 or > HostingLimits.MaxReleases)
        {
            return false;
        }

        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var release in releases)
        {
            if (release is null || !AppOrigins.IsValidVersion(release.Version)
                || release.CreatedAt == default || release.Bytes is < 1 or > HostingLimits.MaxComponentBytes
                || release.Database is { } db && !AppPersonalDatabase.IsBinding(db)
                    && (!Identifiers.IsValidName(db.Name) || !Identifiers.IsValidDocumentId(db.Id))
                || !AppQueues.IsValid(release.Queues, release.Database)
                || !versions.Add(release.Version))
            {
                return false;
            }
        }

        return true;
    }
}
