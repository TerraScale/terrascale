using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed class AppCatalog(DocumentEngine engine, HostingDatabase database)
{
    private sealed record CatalogRelease(string Version, DateTimeOffset CreatedAt, int Bytes, AppDatabase? Database,
        AppPlacement? Placement, string? WriterNode);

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
        string? writerNode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(releases);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !ValidReleases(releases, writerNode))
        {
            return HostingError.Invalid("Invalid application or release metadata.");
        }

        var stored = releases.Select(r => new CatalogRelease(r.Version, r.CreatedAt, r.Bytes, r.Database, r.Placement, writerNode)).ToArray();
        if (expectedUpdatedAt is null)
        {
            var payload = JsonSerializer.SerializeToElement(new { project_id = key.ProjectId, key.Name, releases = stored }, HostingJson.Options);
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
            JsonSerializer.SerializeToElement(new { releases = stored }, HostingJson.Options),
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
            var stored = releases.Deserialize<CatalogRelease[]>(HostingJson.Options);
            if (stored is not { Length: > 0 } || stored[0] is null || stored.Any(r => r is null || r.WriterNode != stored[0].WriterNode))
            {
                return null;
            }
            var items = stored.Select(r => new AppRelease(r.Version, r.CreatedAt, r.Bytes, r.Database, r.Placement)).ToArray();
            var writer = stored[0].WriterNode;
            return ValidReleases(items, writer) ? new AppRecord(key, items, document.UpdatedAt, writer) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidReleases(IReadOnlyList<AppRelease> releases, string? writer)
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
                || !AppRegions.Valid(release.Placement, writer) || !AppRegions.Equivalent(releases[0].Placement, release.Placement)
                || release.Database is { } db && (!Identifiers.IsValidName(db.Name) || !Identifiers.IsValidDocumentId(db.Id))
                || !versions.Add(release.Version))
            {
                return false;
            }
        }

        return true;
    }
}
