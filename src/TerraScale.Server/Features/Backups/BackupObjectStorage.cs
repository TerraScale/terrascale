using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Backups;

public sealed class BackupObjectStorage : IDisposable
{
    public const string LocalBucket = "terrascale-backups";

    private readonly S3ObjectClient? _owned;

    public BackupObjectStorage(S3ObjectClient shared, S3Config s3Config, BackupConfig backupConfig, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(shared);
        ArgumentNullException.ThrowIfNull(s3Config);
        ArgumentNullException.ThrowIfNull(backupConfig);
        if (s3Config.IsEnabled)
        {
            Client = shared;
            Backend = BackupBackend.S3;
            return;
        }

        var localConfig = S3Config.Disabled with
        {
            Mode = S3BackendMode.LocalDisk,
            Bucket = LocalBucket,
            LocalDirectory = Path.GetFullPath(backupConfig.Directory),
        };
        _owned = new S3ObjectClient(localConfig, timeProvider);
        Client = _owned;
        Backend = BackupBackend.Local;
    }

    public S3ObjectClient Client { get; }

    public string Backend { get; }

    public static string ObjectKey(string projectId, string databaseName, string backupId) =>
        $"backups/{projectId}/{databaseName}/{backupId}.sqlite.zst";

    public static string ProjectPrefix(string projectId) => $"backups/{projectId}/";

    public static string DatabasePrefix(string projectId, string databaseName) => $"backups/{projectId}/{databaseName}/";

    public void Dispose() => _owned?.Dispose();
}
