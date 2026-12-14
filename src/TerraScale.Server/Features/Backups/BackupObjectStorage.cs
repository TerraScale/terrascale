using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed class BackupObjectStorage : IDisposable
{
    public const string LocalBucket = "terrascale-backups";

    private readonly ObjectStoreClient? _owned;

    public BackupObjectStorage(ObjectStoreClient shared, StorageConfig storageConfig, BackupConfig backupConfig, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(shared);
        ArgumentNullException.ThrowIfNull(storageConfig);
        ArgumentNullException.ThrowIfNull(backupConfig);
        if (storageConfig.IsEnabled)
        {
            Client = shared;
            Backend = BackupBackend.S3;
            return;
        }

        var localConfig = StorageConfig.Disabled with
        {
            Mode = StorageBackendMode.LocalDisk,
            Bucket = LocalBucket,
            LocalDirectory = Path.GetFullPath(backupConfig.Directory),
        };
        _owned = new ObjectStoreClient(localConfig, timeProvider);
        Client = _owned;
        Backend = BackupBackend.Local;
    }

    public ObjectStoreClient Client { get; }

    public string Backend { get; }

    public static string ObjectKey(string projectId, string databaseName, string backupId) =>
        $"backups/{projectId}/{databaseName}/{backupId}.snapshot.zst";

    public static string DeltaObjectKey(string projectId, string databaseName, string backupId, string? revision = null) =>
        string.IsNullOrEmpty(revision)
            ? $"backups/{projectId}/{databaseName}/{backupId}.delta.zst"
            : $"backups/{projectId}/{databaseName}/{backupId}-{revision}.delta.zst";

    public static string IndexObjectKey(string projectId, string databaseName, string backupId) =>
        $"backups/{projectId}/{databaseName}/{backupId}.idx.zst";

    public static string ProjectPrefix(string projectId) => $"backups/{projectId}/";

    public static string DatabasePrefix(string projectId, string databaseName) => $"backups/{projectId}/{databaseName}/";

    public void Dispose() => _owned?.Dispose();
}
