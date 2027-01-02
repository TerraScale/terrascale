using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const string ChangeSuffix = ".change";

    private static readonly TimeSpan ChangeWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CatalogWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FinishRunning = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ChangePoll = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan ChangeSettlesIn = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ChangeSilentFor = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, PausedDatabase> _changes = new(StringComparer.Ordinal);

    private sealed record PausedFile(string ProjectId, string DatabaseId, string DatabaseName, long Epoch);

    private sealed class PausedDatabase(PausedFile file, long since)
    {
        public PausedFile File { get; } = file;
        public long Since { get; } = since;
        public ulong SeenRevision;
        public long SeenAt = since;
        public int Checking;
        public volatile bool Holds;
    }

    private readonly Lock _changesGate = new();
    private int _changing;

    internal bool IsChanging(string databaseKey) =>
        Volatile.Read(ref _changing) > 0 && _changes.TryGetValue(databaseKey, out var paused) && paused.Holds;

    internal bool IsChanging(DatabaseInfo database) =>
        Volatile.Read(ref _changing) > 0 && _changes.ContainsKey(SystemStore.ResolveEngineKey(database.ProjectId, database.Name));

    internal async ValueTask<bool> WaitForChangeAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        var startedAt = _time.GetTimestamp();
        while (IsChanging(database))
        {
            if (_time.GetElapsedTime(startedAt) >= ChangeWait)
            {
                return false;
            }

            await Task.Delay(ChangePoll, _time, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static string EngineKeyOf(StrongChangeRequest request) => SystemStore.ResolveEngineKey(request.ProjectId, request.DatabaseName);

    private string ChangePath(PausedFile file) => Path.Combine(_directory, KeyOf(file.ProjectId, file.DatabaseId, null) + ChangeSuffix);

    private void LoadChanges()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*" + ChangeSuffix))
        {
            if (JsonSerializer.Deserialize<PausedFile>(File.ReadAllBytes(path), ServerJson.Options) is { } file)
            {
                Pause(file);
            }
        }
    }

    private void SaveChange(PausedFile file)
    {
        var path = ChangePath(file);
        var temporary = path + ".new";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, file, ServerJson.Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        DocumentEngine.SyncDirectory(_directory);
    }

    private async ValueTask<DatabaseInfo?> KnownDatabaseAsync(StrongChangeRequest request, CancellationToken cancellationToken) =>
        _replication.IsQueueNodeReady
        && await _systemStore.GetDatabaseByNameAsync(request.ProjectId, request.DatabaseName, cancellationToken).ConfigureAwait(false) is DatabaseInfo database
        && string.Equals(database.Id, request.DatabaseId, StringComparison.Ordinal)
            ? database
            : null;

    internal async ValueTask<StrongPeerAnswer> AcceptLookAsync(StrongChangeRequest request, CancellationToken cancellationToken)
    {
        if (await KnownDatabaseAsync(request, cancellationToken).ConfigureAwait(false) is null)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        var engineKey = EngineKeyOf(request);
        return await _engine.EnsureLocalAsync(engineKey, cancellationToken).ConfigureAwait(false) is StorageFailure
            ? new StrongPeerAnswer(false, StrongReasons.Refused)
            : await PositionAsync(engineKey, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StrongPeerAnswer> PositionAsync(string engineKey, CancellationToken cancellationToken)
    {
        string[] serves = [.. _databases.Values.Where(state => state.Serving && string.Equals(state.EngineKey, engineKey, StringComparison.Ordinal)).Select(static state => state.Key)];
        if (!_engine.DatabaseExists(engineKey))
        {
            return new StrongPeerAnswer(true, Serves: serves);
        }

        return await _engine.ReadLogLifeAsync(engineKey, cancellationToken: cancellationToken).ConfigureAwait(false) is long life
            && await _engine.GetHeldLastPositionAsync(engineKey, cancellationToken).ConfigureAwait(false) is DatabaseReplicationSummary summary
            ? new StrongPeerAnswer(true, Cursor: summary.LastSeq, LogLife: life, RestoreEpoch: summary.RestoreEpoch, Serves: serves)
            : new StrongPeerAnswer(false, StrongReasons.Refused);
    }

    internal async ValueTask<StrongPeerAnswer> AcceptPauseAsync(StrongChangeRequest request, CancellationToken cancellationToken)
    {
        if (await KnownDatabaseAsync(request, cancellationToken).ConfigureAwait(false) is not { } database || database.ConsistencyEpoch >= request.Epoch)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        var engineKey = EngineKeyOf(request);
        var file = new PausedFile(request.ProjectId, request.DatabaseId, request.DatabaseName, request.Epoch);
        if (_changes.TryGetValue(engineKey, out var other) && other.File.Epoch > request.Epoch)
        {
            return new StrongPeerAnswer(false, StrongReasons.Stale);
        }

        try
        {
            SaveChange(file);
            var paused = Pause(file, other?.Holds == true);
            await Task.Delay(FinishRunning, _time, cancellationToken).ConfigureAwait(false);
            paused.Holds = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "pause", ex.Message);
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        if (_engine.DatabaseExists(engineKey) && await _engine.SkipOpLogSequenceAsync(engineKey, 0, 0, cancellationToken).ConfigureAwait(false) is not null)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        return await PositionAsync(engineKey, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<StrongPeerAnswer> AcceptLevelAsync(StrongChangeRequest request, CancellationToken cancellationToken)
    {
        if (await KnownDatabaseAsync(request, cancellationToken).ConfigureAwait(false) is null)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        var engineKey = EngineKeyOf(request);
        foreach (var copy in request.Copies ?? [])
        {
            if (string.Equals(copy.Node, _config.Node, StringComparison.Ordinal))
            {
                continue;
            }

            if (await CopyApartAsync($"level\n{copy.Node}\n{engineKey}", token => LevelWithAsync(engineKey, copy, request.RestoreEpoch, token)).ConfigureAwait(false) is not { } copied)
            {
                return new StrongPeerAnswer(false, StrongReasons.Copying);
            }

            if (!copied.Ok || await LevelWithAsync(engineKey, copy, request.RestoreEpoch, cancellationToken).ConfigureAwait(false) is { Ok: false })
            {
                return new StrongPeerAnswer(false, StrongReasons.NotSynced);
            }
        }

        if (!_engine.DatabaseExists(engineKey))
        {
            return new StrongPeerAnswer(true);
        }

        if (!await HasNothingOpenAsync(engineKey, null, request.RestoreEpoch, cancellationToken).ConfigureAwait(false))
        {
            return new StrongPeerAnswer(false, StrongReasons.Behind);
        }

        try
        {
            _engine.FlushDatabaseToDisk(engineKey);
            return new StrongPeerAnswer(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "level", ex.Message);
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }
    }

    private async Task<StrongPeerAnswer> LevelWithAsync(string engineKey, StrongCopy copy, long restoreEpoch, CancellationToken cancellationToken) =>
        new((!_engine.DatabaseExists(engineKey) || await _replication.TrackLogLifeAsync(copy.Node, engineKey, copy.LogLife, cancellationToken).ConfigureAwait(false) is not null)
            && await _replication.SyncQueueFromPeerAsync(copy.Node, engineKey, copy.LastSeq, restoreEpoch, cancellationToken).ConfigureAwait(false));

    internal async ValueTask<StrongPeerAnswer> AcceptFinishAsync(StrongChangeRequest request, CancellationToken cancellationToken)
    {
        if (!_changes.TryGetValue(EngineKeyOf(request), out var paused) || paused.File.Epoch != request.Epoch)
        {
            return new StrongPeerAnswer(true);
        }

        if (!request.Committed)
        {
            Resume(paused);
            return new StrongPeerAnswer(true);
        }

        var startedAt = _time.GetTimestamp();
        while (!await ResumeWhenRecordedAsync(paused, cancellationToken).ConfigureAwait(false))
        {
            if (_time.GetElapsedTime(startedAt) >= CatalogWait)
            {
                return new StrongPeerAnswer(false, StrongReasons.Behind);
            }

            await Task.Delay(ChangePoll, _time, cancellationToken).ConfigureAwait(false);
        }

        return new StrongPeerAnswer(true);
    }

    private PausedDatabase Pause(PausedFile file, bool holds = true)
    {
        var paused = new PausedDatabase(file, _time.GetTimestamp()) { Holds = holds };
        lock (_changesGate)
        {
            _changes[SystemStore.ResolveEngineKey(file.ProjectId, file.DatabaseName)] = paused;
            Volatile.Write(ref _changing, _changes.Count);
        }

        return paused;
    }

    private void Resume(PausedDatabase paused)
    {
        lock (_changesGate)
        {
            if (_changes.TryRemove(new KeyValuePair<string, PausedDatabase>(SystemStore.ResolveEngineKey(paused.File.ProjectId, paused.File.DatabaseName), paused)))
            {
                File.Delete(ChangePath(paused.File));
                Volatile.Write(ref _changing, _changes.Count);
            }
        }
    }

    private async ValueTask<bool> ResumeWhenRecordedAsync(PausedDatabase paused, CancellationToken cancellationToken)
    {
        var found = await _systemStore.GetDatabaseByNameAsync(paused.File.ProjectId, paused.File.DatabaseName, cancellationToken).ConfigureAwait(false);
        if (found is SystemStorageError || (found is DatabaseInfo known && string.Equals(known.Id, paused.File.DatabaseId, StringComparison.Ordinal) && known.ConsistencyEpoch < paused.File.Epoch))
        {
            return false;
        }

        if (found is not DatabaseInfo database || !string.Equals(database.Id, paused.File.DatabaseId, StringComparison.Ordinal))
        {
            Resume(paused);
            return true;
        }

        Note(database);
        foreach (var state in _databases.Values.Where(state => string.Equals(state.DatabaseId, database.Id, StringComparison.Ordinal) && !state.Matches(database)))
        {
            await ForgetAsync(state, ForgetReason(state, database), cancellationToken).ConfigureAwait(false);
        }

        if (database.IsStrong && DatabaseRegions.AllowsRegion(database.Regions, _config.Region))
        {
            _ = StateFor(database);
        }

        Resume(paused);
        if (database.IsStrong && DatabaseRegions.AllowsRegion(database.Regions, _config.Region))
        {
            _ = Task.Run(() => FindOwnerQuietlyAsync(database, _stop.Token), CancellationToken.None);
        }

        return true;
    }

    private async Task FindOwnerQuietlyAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        try
        {
            await FindOwnerAsync(StateFor(database), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, database.Name, ex);
        }
    }

    private void KickChanges()
    {
        foreach (var paused in _changes.Values)
        {
            if (Interlocked.Exchange(ref paused.Checking, 1) == 0)
            {
                _ = Task.Run(() => CheckChangeQuietlyAsync(paused, _stop.Token), CancellationToken.None);
            }
        }
    }

    private async Task CheckChangeQuietlyAsync(PausedDatabase paused, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ResumeWhenRecordedAsync(paused, cancellationToken).ConfigureAwait(false) && _time.GetElapsedTime(paused.Since) >= ChangeSettlesIn)
            {
                await SettleChangeAsync(paused, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, paused.File.DatabaseName, ex);
        }
        finally
        {
            Volatile.Write(ref paused.Checking, 0);
        }
    }

    private async ValueTask SettleChangeAsync(PausedDatabase paused, CancellationToken cancellationToken)
    {
        var file = paused.File;
        var key = KeyOf(file.ProjectId, file.DatabaseId, null);
        if (_owners is null || await _owners.GetChangeAsync(key, cancellationToken).ConfigureAwait(false) is not { } seen)
        {
            return;
        }

        if (seen.Change is not { } change)
        {
            Resume(paused);
            return;
        }

        if (change.CommittedEpoch >= file.Epoch)
        {
            if (await _systemStore.GetDatabaseByNameAsync(file.ProjectId, file.DatabaseName, cancellationToken).ConfigureAwait(false) is DatabaseInfo database
                && string.Equals(database.Id, file.DatabaseId, StringComparison.Ordinal))
            {
                await _systemStore.RecordConsistencyAsync(database, change.CommittedMode, change.CommittedEpoch, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (change.Epoch != file.Epoch || change.State is StrongChangeStates.Aborted)
        {
            Resume(paused);
            return;
        }

        if (await HasRestartedAsync(change, cancellationToken).ConfigureAwait(false))
        {
            await _owners.SwapChangeAsync(key, change with { State = StrongChangeStates.Aborted }, seen.Revision, cancellationToken).ConfigureAwait(false);
        }
        else if (seen.Revision is { } revision && revision != paused.SeenRevision)
        {
            paused.SeenRevision = revision;
            paused.SeenAt = _time.GetTimestamp();
        }
        else if (_time.GetElapsedTime(paused.SeenAt) >= ChangeSilentFor)
        {
            await _owners.SwapChangeAsync(key, change with { State = StrongChangeStates.Aborted }, seen.Revision, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> HasRestartedAsync(StrongChange change, CancellationToken cancellationToken)
    {
        var running = string.Equals(change.Node, _config.Node, StringComparison.Ordinal)
            ? _incarnation
            : _discovery.Find(change.Node) is { } peer ? (await _peers.PingAsync(peer, cancellationToken).ConfigureAwait(false))?.Incarnation : null;
        return running is not null && !string.Equals(running, change.Incarnation, StringComparison.Ordinal);
    }

    private bool RepairLater(DatabaseInfo database)
    {
        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        if (_modes.TryGetValue(engineKey, out var known) && !IsChanging(engineKey))
        {
            Pause(new PausedFile(database.ProjectId, database.Id, database.Name, known.Epoch));
        }

        return false;
    }
}
