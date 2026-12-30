using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct DatabaseUnused(string DatabaseKey);

public readonly record struct DatabaseDataMissing(string DatabaseKey, string Trace);

public readonly union DatabaseUnusedOutcome(DatabaseUnused, DatabaseDataMissing, StorageFailure);

public sealed partial class ReplicationCoordinator
{
    public const string DataMissingMessage =
        "The data of this database is missing on this server and no other server has a copy. Nothing was made in its place and its backups are kept. Restore the database from a backup.";

    private const string HeldHere = "this server held it before";

    private static readonly TimeSpan LostFileRecheck = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan MissingLogInterval = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, MissingData> _missing = new(StringComparer.Ordinal);
    private Func<string, CancellationToken, ValueTask<DatabaseUnusedOutcome>>? _unusedChecker;

    private DatabaseUses? _uses;

    private readonly record struct MissingData(long CheckedAt, long LoggedAt);

    public DatabaseUses Uses(SystemStore systemStore) => _uses ??= new DatabaseUses(systemStore, HasIndexedData, _timeProvider);

    public Task SettleUsesAsync() => _uses?.SettleAsync() ?? Task.CompletedTask;

    private bool HasIndexedData(string databaseKey) => _index.Get(databaseKey) is { LastSeq: > 0 };

    private async ValueTask<bool> LostDataAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!LostFile(databaseKey) || !HasIndexedData(databaseKey))
        {
            return false;
        }

        await Task.Delay(LostFileRecheck, _timeProvider, cancellationToken);
        return LostFile(databaseKey) && HasIndexedData(databaseKey);
    }

    public void SetUnusedChecker(Func<string, CancellationToken, ValueTask<DatabaseUnusedOutcome>> checker) =>
        Volatile.Write(ref _unusedChecker, checker);

    public async ValueTask<StorageFailure?> CheckMayMakeFileAsync(string databaseKey, CancellationToken cancellationToken) =>
        await CheckUnusedAsync(databaseKey, cancellationToken) switch
        {
            DatabaseUnused => null,
            DatabaseDataMissing missing => ReportMissing(missing),
            StorageFailure failure => failure,
        };

    private async ValueTask<DatabaseUnusedOutcome> CheckUnusedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!IsTenantKey(databaseKey) || Volatile.Read(ref _unusedChecker) is not { } checker)
        {
            return new DatabaseUnused(databaseKey);
        }

        return HasIndexedData(databaseKey)
            ? new DatabaseDataMissing(databaseKey, HeldHere)
            : await checker(databaseKey, cancellationToken);
    }

    private async ValueTask<ReadGateOutcome?> RefuseSecondFileAsync(FetchRun run, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        if (run.CompletedFrom is not null && run.HolderIsEmpty)
        {
            return null;
        }

        if (run.LostOn is { } node)
        {
            return NoteMissing(new DatabaseDataMissing(databaseKey, HeldOn(node)));
        }

        return await CheckUnusedAsync(databaseKey, cancellationToken) switch
        {
            DatabaseUnused => null,
            DatabaseDataMissing missing => NoteMissing(missing),
            StorageFailure { Kind: StorageContended } => new GateCatchingUp(databaseKey),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private static string HeldOn(string node) => $"server {node} held it before";

    private GateMissing NoteMissing(DatabaseDataMissing missing)
    {
        _ = ReportMissing(missing);
        return new GateMissing(missing.DatabaseKey);
    }

    private StorageFailure ReportMissing(DatabaseDataMissing missing)
    {
        var now = _timeProvider.GetTimestamp();
        var known = _missing.TryGetValue(missing.DatabaseKey, out var before);
        var log = !known || _timeProvider.GetElapsedTime(before.LoggedAt, now) >= MissingLogInterval;
        _missing[missing.DatabaseKey] = new MissingData(now, log ? now : before.LoggedAt);
        if (log)
        {
            LogDataMissing(_logger, missing.DatabaseKey, missing.Trace);
        }

        return new StorageFailure(DataMissingMessage);
    }

    private bool FoundMissing(string databaseKey)
    {
        if (!_missing.TryGetValue(databaseKey, out var found))
        {
            return false;
        }

        if (HoldsCopy(databaseKey))
        {
            _missing.TryRemove(databaseKey, out _);
            return false;
        }

        return _timeProvider.GetElapsedTime(found.CheckedAt) < CatchUpRetryDelay;
    }

    private bool LostFile(string databaseKey) => !_index.Peek(databaseKey).Cold && !_engine.DatabaseExists(databaseKey);

    [LoggerMessage(EventId = 7196, Level = LogLevel.Error, Message = "Data missing: {DatabaseKey} had data ({Trace}), but its file is not on this server and no other server has a copy; no empty file is made in its place, requests are refused and its backups are kept")]
    private static partial void LogDataMissing(ILogger logger, string databaseKey, string trace);
}
