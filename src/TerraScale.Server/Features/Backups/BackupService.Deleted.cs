using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService
{
    private const string BackupRoot = "backups/";

    private const int HlcLogicalBits = 16;

    public bool BackupsAreShared => _storage.Backend == BackupBackend.S3;

    public async ValueTask PurgeDeletedDatabasesAsync(CancellationToken cancellationToken)
    {
        foreach (var projectPrefix in await ListPrefixesAsync(BackupRoot, cancellationToken))
        {
            var projectId = projectPrefix[BackupRoot.Length..^1];
            if (!Identifiers.IsValidDocumentId(projectId) || PlatformIdentity.IsPlatformProject(projectId))
            {
                continue;
            }

            foreach (var databasePrefix in await ListPrefixesAsync(projectPrefix, cancellationToken))
            {
                var databaseName = databasePrefix[projectPrefix.Length..^1];
                if (Identifiers.IsValidName(databaseName)
                    && await _engine.GetDatabaseTombstoneAsync(SystemStore.ProjectDbKey(projectId, databaseName), cancellationToken) is DatabaseTombstone deleted
                    && !await DatabaseExistsInCatalogAsync(projectId, databaseName, cancellationToken))
                {
                    await PurgeDatabaseBackupsAsync(projectId, databaseName, DateTimeOffset.FromUnixTimeMilliseconds(deleted.Hlc >> HlcLogicalBits), cancellationToken);
                }
            }
        }
    }

    private async ValueTask<IReadOnlyList<string>> ListPrefixesAsync(string root, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        string? continuation = null;
        for (var pages = 0; pages < MaxPurgePages; pages++)
        {
            var listed = await _storage.Client.ListPageAsync(
                new ObjectListOptions(Prefix: root, Delimiter: "/", ContinuationToken: continuation, MaxKeys: PurgeListBatch),
                cancellationToken);
            var page = listed switch
            {
                ObjectListPage objects => objects,
                StorageError error => LogListFailure(root, error),
            };
            if (page is null)
            {
                break;
            }

            found.AddRange(page.CommonPrefixes);
            if (!page.IsTruncated || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                break;
            }

            continuation = page.NextContinuationToken;
        }

        return found;
    }
}
