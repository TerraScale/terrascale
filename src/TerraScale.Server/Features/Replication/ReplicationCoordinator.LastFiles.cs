using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private const int LastFilesPage = 200;

    public async ValueTask<int> KeepPushedFilesAsync(string sourceNode, IReadOnlyList<FileOpLogRecord>? files, CancellationToken cancellationToken)
    {
        if (files is not { Count: > 0 and <= LastFilesPage } || _discovery.Find(sourceNode) is null)
        {
            return 0;
        }

        if (!await _blobSync.KeepPushedAsync(sourceNode, files, cancellationToken))
        {
            return 0;
        }

        NoteActivity();
        return files.Count;
    }

    public async Task SendLastFilesAsync(TimeSpan limit)
    {
        using var timeout = new CancellationTokenSource(limit, _timeProvider);
        try
        {
            await Task.WhenAll(_discovery.GetPeers().Where(peer => _discovery.IsReachable(peer.Node)).Select(peer => SendLastFilesAsync(peer, timeout.Token)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogLastFilesUnsent(_logger, ex.Message);
        }
    }

    private async Task SendLastFilesAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        if (!_filePullAcks.TryGetValue(peer.Node, out var read))
        {
            return;
        }

        var sent = 0;
        for (var after = read.Seq; ;)
        {
            var listed = await _blobSync.FileCatalog.ListOpLogPageAsync(after, LastFilesPage, olderFormatCaller: false, cancellationToken);
            var items = listed switch
            {
                FileOpLogPage page => page.Items,
                FileCatalogStorageError failure => throw new IOException(failure.Message),
            };
            if (items.Count == 0)
            {
                break;
            }

            var pushed = await _client.PushBatchAsync(peer, new ReplicationPushBatchRequest(_config.NodeId, []) { Files = items }, cancellationToken);
            if (pushed is not ReplicationPushBatchResponse { FilesKept: > 0 } kept)
            {
                break;
            }

            sent += kept.FilesKept;
            after = items[^1].Seq;
        }

        if (sent > 0)
        {
            LogLastFilesSent(_logger, sent, peer.Node);
        }
    }

    [LoggerMessage(EventId = 7197, Level = LogLevel.Information, Message = "Replication sent the last {Count} file entries to {Node} before this server stops")]
    private static partial void LogLastFilesSent(ILogger logger, int count, string node);

    [LoggerMessage(EventId = 7198, Level = LogLevel.Warning, Message = "Replication could not send the last file entries before this server stops; the others read them after its next start: {Reason}")]
    private static partial void LogLastFilesUnsent(ILogger logger, string reason);
}
