using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed class AppReleaseStore(DocumentEngine engine, HostingDatabase database)
{
    private const int MaxListedApps = 1000;

    public async ValueTask<AppReleaseAppRecordsResult> ListAsync(string projectId, CancellationToken cancellationToken)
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

    public async ValueTask<AppReleaseAppRecordResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppReleaseAppRecordResult> SaveAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> releases,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(releases);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name) || !ValidReleases(releases))
        {
            return HostingError.Invalid("Invalid application or release metadata.");
        }

        var serializedReleases = SerializeReleases(releases);
        if (expectedUpdatedAt is null)
        {
            var payload = JsonSerializer.SerializeToElement(
                new { project_id = key.ProjectId, name = key.Name, releases = serializedReleases },
                HostingJson.Options);
            return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.Apps, payload, key.Id, cancellationToken).ConfigureAwait(false) switch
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
            JsonSerializer.SerializeToElement(new { releases = serializedReleases }, HostingJson.Options),
            partial: true,
            expectedUpdatedAt.Value.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => ReadRecord(document, key),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<HostingResult> DeleteAsync(AppReleaseAppRecord record, CancellationToken cancellationToken)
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
            cancellationToken).ConfigureAwait(false) switch
        {
            DocumentDeleted => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed => HostingError.Conflict(),
            CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => HostingError.Storage(),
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

    private static AppReleaseAppRecordsResult ReadPage(QueryResponse page, string projectId)
    {
        var records = new List<AppReleaseAppRecord>(page.Items.Count);
        foreach (var document in page.Items)
        {
            if (Read(document, projectId) is not { } record)
            {
                return HostingError.Storage();
            }
            records.Add(record);
        }

        return new AppReleaseAppRecords(records);
    }

    private static AppReleaseAppRecordResult ReadRecord(StoredDocument document, AppKey key) =>
        Read(document, key.ProjectId) is { } record && record.Key == key ? record : HostingError.Storage();

    private static AppReleaseAppRecord? Read(StoredDocument document, string projectId)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(projectId) || !Identifiers.IsValidDocumentId(projectId)
            || !document.Data.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } appName || !AppOrigins.IsValidName(appName)
            || !document.Data.TryGetValue("releases", out var releasesEl) || releasesEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var count = releasesEl.GetArrayLength();
        if (count is < 1 or > AppReleaseLimits.MaxReleases)
        {
            return null;
        }

        var key = new AppKey(projectId, appName);
        if (document.Id != key.Id || document.UpdatedAt == default)
        {
            return null;
        }

        var releases = new AppReleaseRecord[count];
        var versions = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in releasesEl.EnumerateArray())
        {
            var parsed = ReadRelease(item);
            if (parsed is null || !versions.Add(parsed.Version))
            {
                return null;
            }
            releases[index++] = parsed;
        }

        return new AppReleaseAppRecord(key, releases, document.UpdatedAt);
    }

    private static AppReleaseRecord? ReadRelease(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!item.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String
            || versionEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
            || !item.TryGetProperty("createdAt", out var createdAtEl) || createdAtEl.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(createdAtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt)
            || createdAt == default)
        {
            return null;
        }

        var hasModule = item.TryGetProperty("moduleSha256", out var moduleShaEl) && moduleShaEl.ValueKind == JsonValueKind.String;
        var hasManifest = item.TryGetProperty("manifest", out var manifestEl) && manifestEl.ValueKind == JsonValueKind.Object;
        if (!hasModule || !hasManifest)
        {
            long legacyBytes = 0;
            if (item.TryGetProperty("bytes", out var bytesEl) && bytesEl.ValueKind == JsonValueKind.Number)
            {
                bytesEl.TryGetInt64(out legacyBytes);
            }
            if (legacyBytes < 0)
            {
                return null;
            }
            return new AppReleaseRecord(
                Version: version,
                CreatedAt: createdAt,
                ModuleSha256: null,
                ModuleBytes: legacyBytes,
                Manifest: null,
                AssetIndexSha256: null,
                AssetCount: 0,
                AssetBytes: 0,
                NeedsRedeploy: true)
            {
                LegacyRaw = item.Clone(),
            };
        }

        var moduleSha = moduleShaEl.GetString();
        if (!AppOrigins.IsValidVersion(moduleSha)
            || !item.TryGetProperty("moduleBytes", out var moduleBytesEl) || moduleBytesEl.ValueKind != JsonValueKind.Number
            || !moduleBytesEl.TryGetInt64(out var moduleBytes)
            || moduleBytes is < 8 or > AppPlatformLimits.MaxModuleBytes)
        {
            return null;
        }

        string? assetIndexSha = null;
        if (item.TryGetProperty("assetIndexSha256", out var indexEl) && indexEl.ValueKind != JsonValueKind.Null)
        {
            if (indexEl.ValueKind != JsonValueKind.String || indexEl.GetString() is not { } parsedSha || !AppOrigins.IsValidVersion(parsedSha))
            {
                return null;
            }
            assetIndexSha = parsedSha;
        }

        var assetCount = 0;
        if (item.TryGetProperty("assetCount", out var countEl) && countEl.ValueKind != JsonValueKind.Null)
        {
            if (countEl.ValueKind != JsonValueKind.Number || !countEl.TryGetInt32(out assetCount)
                || assetCount is < 0 or > AppPlatformLimits.MaxAssets)
            {
                return null;
            }
        }

        long assetBytes = 0;
        if (item.TryGetProperty("assetBytes", out var assetBytesEl) && assetBytesEl.ValueKind != JsonValueKind.Null)
        {
            if (assetBytesEl.ValueKind != JsonValueKind.Number || !assetBytesEl.TryGetInt64(out assetBytes)
                || assetBytes < 0 || assetBytes > AppPlatformLimits.MaxAssetBundleBytes)
            {
                return null;
            }
        }

        if (assetCount > 0 && assetIndexSha is null)
        {
            return null;
        }

        return new AppReleaseRecord(
            Version: version,
            CreatedAt: createdAt,
            ModuleSha256: moduleSha,
            ModuleBytes: moduleBytes,
            Manifest: manifestEl.Clone(),
            AssetIndexSha256: assetIndexSha,
            AssetCount: assetCount,
            AssetBytes: assetBytes,
            NeedsRedeploy: false,
            Timings: AppDeployment.Read(item));
    }

    private static bool ValidReleases(IReadOnlyList<AppReleaseRecord> releases)
    {
        if (releases.Count is < 1 or > AppReleaseLimits.MaxReleases)
        {
            return false;
        }

        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var release in releases)
        {
            if (release is null || !AppOrigins.IsValidVersion(release.Version) || release.CreatedAt == default
                || !versions.Add(release.Version))
            {
                return false;
            }

            if (release.NeedsRedeploy)
            {
                if (release.ModuleBytes < 0)
                {
                    return false;
                }
                continue;
            }

            if (!AppOrigins.IsValidVersion(release.ModuleSha256)
                || release.ModuleBytes is < 8 or > AppPlatformLimits.MaxModuleBytes
                || release.Manifest is not { ValueKind: JsonValueKind.Object }
                || release.AssetCount is < 0 or > AppPlatformLimits.MaxAssets
                || release.AssetBytes < 0 || release.AssetBytes > AppPlatformLimits.MaxAssetBundleBytes
                || (release.AssetIndexSha256 is not null && !AppOrigins.IsValidVersion(release.AssetIndexSha256))
                || (release.AssetCount > 0 && release.AssetIndexSha256 is null))
            {
                return false;
            }
        }

        return true;
    }
}
