using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;
using static TerraScale.Server.Features.DashboardPreferences.DashboardPreferencesSchema;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed partial class DashboardPreferencesStore
{
    internal async ValueTask<DashboardMigrationReport> MigrateDashboardAsync(string data, string[] command, CancellationToken ct)
    {
        if (!_legacy || command is not (["dashboard-prepare" or "dashboard-check"] or ["dashboard-retire", { Length: 64 }]))
        {
            return new(false, "Expected a legacy Dashboard store and a valid migration command.");
        }

        await _cutover.WaitAsync(ct);
        try
        {
            var prepare = command[0] == "dashboard-prepare";
            var result = await CompareDashboardAsync(prepare, ct);
            if (!result.Passed || command[0] != "dashboard-retire")
            {
                return result;
            }

            if (!string.Equals(result.Digest, command[1], StringComparison.Ordinal))
            {
                return new(false, "The verified fleet digest has changed.");
            }

            return await RetireDashboardAsync(data, result, ct);
        }
        finally
        {
            _cutover.Release();
        }
    }

    private async ValueTask<DashboardMigrationReport> CompareDashboardAsync(bool prepare, CancellationToken ct)
    {
        const string old = SystemStore.DashboardDb;
        if (!engine.DatabaseExists(old) || !await HasSharedSchemaAsync(old, ct))
        {
            return new(false, "Missing or unexpected legacy Dashboard schema.");
        }

        var projects = await ReadAllAsync(SystemStore.SystemDb, "projects", ct);
        var views = await ReadAllAsync(old, ViewsCollection, ct);
        var defaults = await ReadAllAsync(old, DefaultsCollection, ct);
        if (projects is not { Count: > 0 } || views is null || defaults is null)
        {
            return new(false, "Cannot read the projects, views or defaults.");
        }

        var byProject = views.ToLookup(row => SystemDocuments.ReadString(row, ProjectField), StringComparer.Ordinal);
        var byId = defaults.ToDictionary(row => row.Id, StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var copied = 0;
        foreach (var project in projects)
        {
            var id = project.Id;
            var key = ProjectDashboard.Key(id);
            var rows = byProject[id].ToArray();
            byId.Remove(id, out var selection);
            if (rows.Length > MaxViews || selection is not null &&
                (SystemDocuments.ReadString(selection, ProjectField) != id ||
                 !rows.Any(view => view.Id == SystemDocuments.ReadString(selection, ViewField))))
            {
                return new(false, "Invalid project default or excessive view count.");
            }

            if (prepare)
            {
                if (await EnsureProjectAsync(id, ct) is { } error)
                {
                    return new(false, error.Message);
                }

                if (await EnsureSchemaAsync(key, Shared, ct) is SystemStorageError)
                {
                    return new(false, "Could not initialize a project Dashboard.");
                }
            }

            var valid = await systemStore.GetDatabaseByNameAsync(PlatformIdentity.ProjectId, ProjectDashboard.Handle(id), ct) switch
            {
                DatabaseInfo db => await CheckProjectAsync(db, id, ct) is null,
                SystemNotFound or SystemStorageError => false,
            };
            if (!valid || !engine.DatabaseExists(key) || !await HasSharedSchemaAsync(key, ct))
            {
                return new(false, "Project Dashboard binding or schema is not ready.");
            }

            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new[] { id, key }, ServerJson.Options));
            if (!await MatchRowsAsync(key, ViewsCollection, rows, prepare, hash, ct)
                || !await MatchRowsAsync(key, DefaultsCollection, selection is null ? [] : [selection], prepare, hash, ct))
            {
                return new(false, "Source and destination rows differ.");
            }
            copied += rows.Length;
        }

        if (copied != views.Count || byId.Count != 0)
        {
            return new(false, "A saved view or default has no matching project.");
        }

        return new(true, prepare ? "prepared" : "verified", projects.Count, copied, defaults.Count, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private async ValueTask<bool> HasSharedSchemaAsync(string key, CancellationToken ct) =>
        await engine.ListCollectionsAsync(key, ct) switch
        {
            IReadOnlyList<CollectionDefinition> actual => actual.Count == Shared.Count && Shared.All(expected =>
                actual.Any(item => item.Name == expected.Name && item.Mode == expected.Mode
                    && item.Fields.Select(field => (field.Name, field.Type, field.Required))
                        .SequenceEqual((expected.Fields ?? []).Select(field => (field.Name, field.Type, field.Required))))),
            StorageFailure => false,
        };

    private async ValueTask<List<StoredDocument>?> ReadAllAsync(string key, string collection, CancellationToken ct)
    {
        List<StoredDocument> rows = [];
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Sort: [new SortSpec("id")], Limit: 200, IncludeTotal: false, Cursor: cursor);
            var page = await engine.QueryAsync(key, collection, request, ct) switch
            {
                QueryResponse result => result,
                CollectionNotFound or EngineValidationFailure or StorageFailure => null,
            };
            if (page is null || rows.Count + page.Items.Count > 100_000)
            {
                return null;
            }
            rows.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return rows;
    }

    private async ValueTask<bool> MatchRowsAsync(
        string key,
        string collection,
        StoredDocument[] source,
        bool prepare,
        IncrementalHash hash,
        CancellationToken ct)
    {
        var rows = await ReadAllAsync(key, collection, ct);
        if (rows is null || rows.Count > source.Length)
        {
            return false;
        }

        if (prepare && rows.Count < source.Length)
        {
            foreach (var row in source.Where(row => !rows.Any(item => item.Id == row.Id)))
            {
                var payload = JsonSerializer.SerializeToElement(row.Data, ServerJson.Options);
                var inserted = await engine.InsertDocumentAsync(key, collection, payload, row.Id, ct) switch
                {
                    StoredDocument => true,
                    DocumentNotFound or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
                };
                if (!inserted)
                {
                    return false;
                }
            }
            return await MatchRowsAsync(key, collection, source, false, hash, ct);
        }

        if (rows.Count != source.Length)
        {
            return false;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var original = source[index];
            if (original.Id != row.Id || original.Data.Count != row.Data.Count ||
                !original.Data.All(pair => row.Data.TryGetValue(pair.Key, out var value) && JsonElement.DeepEquals(pair.Value, value)))
            {
                return false;
            }
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new[] { collection, row.Id }, ServerJson.Options));
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(original.Data.OrderBy(pair => pair.Key, StringComparer.Ordinal), ServerJson.Options));
        }
        return true;
    }

    private async ValueTask<DashboardMigrationReport> RetireDashboardAsync(string data, DashboardMigrationReport report, CancellationToken ct)
    {
        const string old = SystemStore.DashboardDb;
        var archive = Directory.CreateDirectory(Path.Combine(data, "dashboard-archive"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(archive.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var path = Path.Combine(archive.FullName, $"{report.Digest}-{Guid.NewGuid():N}.snapshot");
        var exported = await engine.ExportSnapshotAsync(old, path, durable: true, ct) switch
        {
            SnapshotExported => true,
            SnapshotNotFound or StorageFailure => false,
        };
        if (!exported || new FileInfo(path).Length == 0)
        {
            return new(false, "Could not archive the shared Dashboard.");
        }

        const string system = SystemStore.SystemDb;
        const string databases = SystemStore.DatabasesCol;
        const string handle = PlatformIdentity.DashboardDatabaseId;
        var removed = await engine.GetDocumentAsync(system, databases, handle, cancellationToken: ct) switch
        {
            DocumentNotFound => true,
            StoredDocument row when SystemDocuments.ReadString(row, "project_id") == PlatformIdentity.ProjectId
                && SystemDocuments.ReadString(row, "name") == PlatformIdentity.DashboardDatabaseName =>
                await engine.DeleteDocumentAsync(system, databases, handle, ct) switch
                {
                    DocumentDeleted or DocumentNotFound => true,
                    CollectionNotFound or ForeignKeyFailure or StorageFailure => false,
                },
            StoredDocument or CollectionNotFound or EngineValidationFailure or StorageFailure => false,
        };
        if (!removed)
        {
            return new(false, "Cannot retire the reserved Dashboard handle.");
        }

        var deleted = await engine.DeleteDatabaseAsync(old, ct) switch
        {
            DatabaseDeleted => !engine.DatabaseExists(old),
            DatabaseBusy or StorageFailure => false,
        };
        if (!deleted)
        {
            return new(false, "Legacy Dashboard is busy or deletion failed.");
        }
        _legacy = false;
        return report with { Status = "retired" };
    }
}
