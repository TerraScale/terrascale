using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public sealed partial class OpLogCompactionWorker
{
    private readonly HashSet<string> _splitsCounted = new(StringComparer.Ordinal);

    private async ValueTask CountSplitsOnceAsync(string databaseKey, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_splitsCounted.Add(databaseKey))
            {
                return;
            }
        }

        var counted = await engine.CountSplitCascadeChildrenAsync(databaseKey, cancellationToken);
        switch (counted)
        {
            case SplitCascadeCount count:
                if (splits.Note(databaseKey, count.Children) && count.Children > 0)
                {
                    LogSplitCascade(logger, databaseKey, count.Children, count.Parents);
                }

                break;
            case DatabaseNotLocal:
                splits.Forget(databaseKey);
                break;
            case StorageFailure failure:
                lock (_lock)
                {
                    _splitsCounted.Remove(databaseKey);
                }

                LogSplitCountFailed(logger, databaseKey, failure.Detail);
                break;
        }
    }

    [LoggerMessage(EventId = 7182, Level = LogLevel.Warning, Message = "Database {DatabaseKey} has {Children} child document(s) that a cascade delete removed although {Parents} parent(s) came back on a newer write; other nodes may still hold them (splitCascadeChildren)")]
    private static partial void LogSplitCascade(ILogger logger, string databaseKey, long children, long parents);

    [LoggerMessage(EventId = 7183, Level = LogLevel.Warning, Message = "Counting split cascade children of database {DatabaseKey} failed; retrying next pass: {Detail}")]
    private static partial void LogSplitCountFailed(ILogger logger, string databaseKey, string detail);
}
