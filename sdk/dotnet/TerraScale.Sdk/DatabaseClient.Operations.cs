namespace TerraScale.Sdk;

public sealed partial class DatabaseClient
{
    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoHeaders = [];

    public Task<GetDatabaseStorageOutcome> GetStorageAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<DatabaseStorageStatus, GetDatabaseStorageOutcome>(
            $"{Path}/storage",
            SdkWireJsonContext.Default.DatabaseStorageStatus,
            static body => body,
            cancellationToken);

    public Task<EvictDatabaseOutcome> EvictAsync(CancellationToken cancellationToken = default) =>
        Transport.PostEmptyAsync<EvictDatabaseResponse, EvictDatabaseOutcome>(
            $"{Path}/evict",
            SdkWireJsonContext.Default.EvictDatabaseResponse,
            static body => body,
            cancellationToken);

    public Task<CreateBackupOutcome> CreateBackupAsync(string? label = null, CancellationToken cancellationToken = default) =>
        Transport.SendBodyAsync<CreateBackupRequest, BackupInfo, CreateBackupOutcome>(
            HttpMethod.Post,
            $"{Path}/backups",
            new CreateBackupRequest(label),
            SdkWireJsonContext.Default.CreateBackupRequest,
            SdkWireJsonContext.Default.BackupInfo,
            static body => body,
            cancellationToken);

    public Task<ListBackupsOutcome> ListBackupsAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<ItemsResponse<BackupInfo>, ListBackupsOutcome>(
            $"{Path}/backups",
            SdkWireJsonContext.Default.ItemsResponseBackupInfo,
            static body => body.Items,
            cancellationToken);

    public Task<GetBackupListOutcome> GetBackupListAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<BackupList, GetBackupListOutcome>(
            $"{Path}/backups",
            SdkWireJsonContext.Default.BackupList,
            static body => body,
            cancellationToken);

    public Task<DownloadBackupOutcome> DownloadBackupAsync(string backupId, CancellationToken cancellationToken = default) =>
        Transport.SendStreamAsync<DownloadBackupOutcome>(
            HttpMethod.Get,
            $"{BackupPath(backupId)}/download",
            "*/*",
            NoHeaders,
            (response, stream) => new DownloadedBackup(response, stream, backupId),
            cancellationToken);

    public Task<RestoreBackupOutcome> RestoreBackupAsync(string backupId, CancellationToken cancellationToken = default) =>
        Transport.PostEmptyAsync<RestoreBackupResponse, RestoreBackupOutcome>(
            $"{BackupPath(backupId)}/restore",
            SdkWireJsonContext.Default.RestoreBackupResponse,
            static body => body,
            cancellationToken);

    public Task<DeleteBackupOutcome> DeleteBackupAsync(string backupId, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<BackupDeletedResponse, DeleteBackupOutcome>(
            BackupPath(backupId),
            SdkWireJsonContext.Default.BackupDeletedResponse,
            static body => body,
            cancellationToken);

    private string BackupPath(string backupId) => $"{Path}/backups/{SdkPath.Segment(backupId)}";
}
