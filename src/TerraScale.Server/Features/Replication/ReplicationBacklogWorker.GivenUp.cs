using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBacklogWorker
{
    private const int NamedAtOnce = 20;

    private readonly HashSet<(string DatabaseKey, string LetterId)> _named = [];

    private async ValueTask ReportGivenUpAsync(int total, CancellationToken cancellationToken)
    {
        if (total == 0)
        {
            _named.Clear();
            return;
        }

        var open = new HashSet<(string DatabaseKey, string LetterId)>();
        var named = 0;
        foreach (var databaseKey in engine.GetGivenUpDatabases())
        {
            if (await engine.ListGivenUpChangesAsync(databaseKey, NamedAtOnce, cancellationToken) is not IReadOnlyList<GivenUpChange> changes)
            {
                continue;
            }

            foreach (var change in changes)
            {
                var key = (databaseKey, change.LetterId);
                if (_named.Contains(key))
                {
                    open.Add(key);
                }
                else if (named < NamedAtOnce)
                {
                    named++;
                    open.Add(key);
                    LogGivenUp(logger, change.DatabaseKey, change.Kind, change.Collection, change.ReasonCode, change.Reason, change.OriginNode, change.MadeAt, change.GivenUpAt, change.Attempts);
                    if (string.Equals(change.ReasonCode, DeadLetterReasons.DatabaseNewerOps, StringComparison.Ordinal))
                    {
                        LogDeleteNotCarriedOut(logger, change.DatabaseKey, change.Reason);
                    }
                }
            }
        }

        _named.Clear();
        _named.UnionWith(open);
        if (total > _named.Count)
        {
            LogGivenUpUnnamed(logger, total - _named.Count);
        }
    }

    [LoggerMessage(EventId = 7164, Level = LogLevel.Warning, Message = "Replication gave up a change in {DatabaseKey}: kind={Kind}, collection={Collection}, code={ReasonCode}, reason={Reason}, writtenBy={Node}, madeAt={MadeAt}, givenUpAt={GivenUpAt}, tries={Tries}")]
    private static partial void LogGivenUp(ILogger logger, string databaseKey, string kind, string collection, string reasonCode, string reason, string node, string madeAt, string givenUpAt, int tries);

    [LoggerMessage(EventId = 7166, Level = LogLevel.Warning, Message = "{DatabaseKey} was deleted on another server and still holds what is older than that here, because newer writes came in and could not be kept apart safely ({Reason}). To remove it, delete the database once more while nothing writes to it. This deletes its current content as well. Then wait 10 minutes before you create it again")]
    private static partial void LogDeleteNotCarriedOut(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7165, Level = LogLevel.Warning, Message = "Replication gave up {Count} more change(s) that are not named here")]
    private static partial void LogGivenUpUnnamed(ILogger logger, int count);
}
