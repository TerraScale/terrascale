using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private readonly Channel<OriginsWanted> _originsWanted = Channel.CreateUnbounded<OriginsWanted>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    public async Task OriginsLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var wanted in _originsWanted.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await ReadOriginsAsync(wanted, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _index.ReleaseOrigins(wanted.DatabaseKey, wanted.Version);
                LogOriginsReadCrashed(_logger, wanted.DatabaseKey, ex);
            }
        }
    }

    private void RequestOrigins(string databaseKey, int version)
    {
        if (!_originsWanted.Writer.TryWrite(new OriginsWanted(databaseKey, version)))
        {
            _index.ReleaseOrigins(databaseKey, version);
        }
    }

    private async ValueTask ReadOriginsAsync(OriginsWanted wanted, CancellationToken cancellationToken)
    {
        var summary = _engine.DatabaseExists(wanted.DatabaseKey)
            ? await _engine.GetHeldReplicationSummaryAsync(wanted.DatabaseKey, cancellationToken)
            : new StorageFailure($"Database {wanted.DatabaseKey} is not held locally.");
        var origins = summary switch
        {
            DatabaseReplicationSummary found => found.Origins,
            StorageFailure failure => OriginsUnread(wanted.DatabaseKey, failure.Detail),
        };
        if (origins is null)
        {
            _index.ReleaseOrigins(wanted.DatabaseKey, wanted.Version);
            return;
        }

        _index.CompleteOrigins(wanted.DatabaseKey, wanted.Version, origins);
    }

    private IReadOnlyDictionary<string, long>? OriginsUnread(string databaseKey, string detail)
    {
        LogOriginsReadFailed(_logger, databaseKey, detail);
        return null;
    }

    private bool LacksOnlyOwnOperations(ChangeIndexRow? mine, string node, ChangeIndexRow theirs) =>
        mine is not null
        && mine.RestoreEpoch == theirs.RestoreEpoch
        && TrustsOwnHistory(node)
        && theirs.ForeignHighWater(_config.NodeId) is { } foreign
        && (foreign <= 0 || mine.CursorFor(node) >= foreign);

    private bool TrustsOwnHistory(string node) =>
        !_uncleanStart || Volatile.Read(ref _allVerified) == 1 || _verifiedPeers.ContainsKey(node);

    private readonly record struct OriginsWanted(string DatabaseKey, int Version);

    [LoggerMessage(EventId = 7153, Level = LogLevel.Warning, Message = "Replication could not read the per-origin high-water marks of {DatabaseKey}; peers compare it by sequence alone until its next change: {Detail}")]
    private static partial void LogOriginsReadFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7154, Level = LogLevel.Error, Message = "Replication per-origin high-water read of {DatabaseKey} failed unexpectedly; it is retried on its next change")]
    private static partial void LogOriginsReadCrashed(ILogger logger, string databaseKey, Exception exception);
}
