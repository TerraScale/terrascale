using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private static readonly TimeSpan LevelFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PausedLevelFor = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RestoreLevelFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LookTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PauseTimeout = TimeSpan.FromSeconds(10);

    private sealed class ChangeClaim(string key, StrongChange change, ulong? revision) : IDisposable
    {
        public string Key { get; } = key;
        public StrongChange Change = change;
        public ulong? Revision = revision;
        public readonly SemaphoreSlim Turn = new(1, 1);

        public void Dispose() => Turn.Dispose();
    }

    internal ValueTask<StrongChangeOutcome> ChangeConsistencyAsync(DatabaseInfo database, string consistency) =>
        ChangeAsync(database, consistency, replace: null);

    internal ValueTask<StrongChangeOutcome> ReplaceContentAsync(DatabaseInfo database, Func<CancellationToken, ValueTask<bool>> replace) =>
        ChangeAsync(database, database.Consistency, replace);

    private async ValueTask<StrongChangeOutcome> ChangeAsync(DatabaseInfo database, string consistency, Func<CancellationToken, ValueTask<bool>>? replace)
    {
        var cancellationToken = _stop.Token;
        if (Alone)
        {
            return replace is not null && !await replace(cancellationToken).ConfigureAwait(false)
                ? new StrongNotChanged("The content could not be replaced.")
                : await RecordAsync(database, consistency, database.ConsistencyEpoch + 1, cancellationToken).ConfigureAwait(false);
        }

        if (_owners is null)
        {
            return new StrongNotChanged("This change needs the message broker, which this server does not have.");
        }

        var peers = PeersOf(database.Regions);
        var asked = new StrongChangeRequest(database.ProjectId, database.Id, database.Name, 0);
        if (await AskAllAsync(peers, "look", asked, LookTimeout, AcceptLookAsync, cancellationToken).ConfigureAwait(false) is not { } first)
        {
            return new StrongNotChanged("A server of this database cannot be reached. All of its servers must be online for this change. Retry shortly.");
        }

        if (replace is null && !await LevelAsync(peers, asked, first, LevelFor, cancellationToken).ConfigureAwait(false))
        {
            return new StrongNotChanged("The servers of this database are still catching up with each other. Retry shortly.");
        }

        if (await ClaimAsync(database, consistency, cancellationToken).ConfigureAwait(false) is not { } claim)
        {
            return new StrongNotChanged("Another change of this database is running, or the ownership store did not answer. Retry shortly.");
        }

        using (claim)
        {
            return await ChangeClaimedAsync(database, claim, peers, replace, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<StrongChangeOutcome> ChangeClaimedAsync(
        DatabaseInfo database, ChangeClaim claim, PeerDescriptor[] peers, Func<CancellationToken, ValueTask<bool>>? replace, CancellationToken cancellationToken)
    {
        var request = new StrongChangeRequest(database.ProjectId, database.Id, database.Name, claim.Change.Epoch);
        using var beating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var beat = BeatAsync(claim, beating.Token);
        string? problem;
        try
        {
            problem = await PrepareAsync(database, request, peers, replace, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await beating.CancelAsync().ConfigureAwait(false);
            await beat.ConfigureAwait(false);
        }

        var wanted = problem is null
            ? claim.Change with { State = StrongChangeStates.Committed, CommittedEpoch = claim.Change.Epoch, CommittedMode = claim.Change.Mode }
            : claim.Change with { State = StrongChangeStates.Aborted };
        if (await DecideAsync(claim, wanted, cancellationToken).ConfigureAwait(false) is not { } decided)
        {
            return new StrongNotChanged("The change could not be confirmed in time. It is finished or undone within a minute; read the database before you send it again.");
        }

        if (decided.CommittedEpoch < request.Epoch)
        {
            await AskAllAsync(peers, "finish", request, PauseTimeout, AcceptFinishAsync, cancellationToken).ConfigureAwait(false);
            return new StrongNotChanged(problem ?? "The change took too long and was undone. Retry shortly.");
        }

        var recorded = await RecordAsync(database, claim.Change.Mode, request.Epoch, cancellationToken).ConfigureAwait(false);
        await AskAllAsync(peers, "finish", request with { Committed = true }, PauseTimeout, AcceptFinishAsync, cancellationToken).ConfigureAwait(false);
        return recorded;
    }

    private async ValueTask<string?> PrepareAsync(
        DatabaseInfo database, StrongChangeRequest request, PeerDescriptor[] peers, Func<CancellationToken, ValueTask<bool>>? replace, CancellationToken cancellationToken)
    {
        if (await AskAllAsync(peers, "pause", request, PauseTimeout, AcceptPauseAsync, cancellationToken).ConfigureAwait(false) is not { } positions)
        {
            return "A server of this database did not pause its writes in time. Retry shortly.";
        }

        if (replace is null)
        {
            return !await OwnersServeAsync(database, positions, cancellationToken).ConfigureAwait(false)
                ? "The server with the newest data of this database is not ready. Retry when it is back."
                : !await LevelAsync(peers, request, positions, PausedLevelFor, cancellationToken).ConfigureAwait(false) || !HasSamePeers(database, peers)
                    ? "The servers of this database did not catch up with each other in time. Retry shortly."
                    : null;
        }

        if (!await replace(cancellationToken).ConfigureAwait(false))
        {
            return "The content could not be replaced.";
        }

        var restored = await PositionAsync(EngineKeyOf(request), cancellationToken).ConfigureAwait(false);
        await LevelAsync(peers, request, new Dictionary<string, StrongPeerAnswer>(StringComparer.Ordinal) { [_config.Node] = restored }, RestoreLevelFor, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private bool HasSamePeers(DatabaseInfo database, PeerDescriptor[] peers) =>
        PeersOf(database.Regions).Select(static peer => peer.Node).ToHashSet(StringComparer.Ordinal).SetEquals(peers.Select(static peer => peer.Node));

    private async ValueTask<bool> OwnersServeAsync(DatabaseInfo database, Dictionary<string, StrongPeerAnswer> positions, CancellationToken cancellationToken)
    {
        if (!database.IsStrong)
        {
            return true;
        }

        IReadOnlyList<string?> scopes = database.IsRegional ? [.. database.Regions.Select(static region => region.ToLowerInvariant())] : [null];
        foreach (var scope in scopes)
        {
            var key = KeyOf(database.ProjectId, database.Id, scope, database.ConsistencyEpoch);
            switch (await _owners!.GetAsync(key, cancellationToken).ConfigureAwait(false))
            {
                case StrongEntryMissing:
                    break;
                case StrongEntryFound found when positions.TryGetValue(found.Entry.Owner, out var owner) && owner.Serves?.Contains(key, StringComparer.Ordinal) == true:
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private async ValueTask<bool> LevelAsync(
        PeerDescriptor[] peers, StrongChangeRequest request, Dictionary<string, StrongPeerAnswer> positions, TimeSpan limit, CancellationToken cancellationToken)
    {
        var level = request with
        {
            RestoreEpoch = positions.Values.Max(static position => position.RestoreEpoch),
            Copies = [.. positions.Select(static position => new StrongCopy(position.Key, position.Value.Cursor, position.Value.LogLife))],
        };
        var startedAt = _time.GetTimestamp();
        while (await AskAllAsync(peers, "level", level, StrongPeerClient.SyncTimeout, AcceptLevelAsync, cancellationToken).ConfigureAwait(false) is null)
        {
            if (_time.GetElapsedTime(startedAt) >= limit)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private async ValueTask<Dictionary<string, StrongPeerAnswer>?> AskAllAsync(
        PeerDescriptor[] peers,
        string route,
        StrongChangeRequest request,
        TimeSpan timeout,
        Func<StrongChangeRequest, CancellationToken, ValueTask<StrongPeerAnswer>> here,
        CancellationToken cancellationToken)
    {
        var mine = here(request, cancellationToken).AsTask();
        var theirs = await Task.WhenAll(peers.Select(peer => _peers.PostAsync(peer, route, request, timeout, cancellationToken).AsTask())).ConfigureAwait(false);
        var answers = new Dictionary<string, StrongPeerAnswer>(StringComparer.Ordinal) { [_config.Node] = await mine.ConfigureAwait(false) };
        for (var i = 0; i < peers.Length; i++)
        {
            answers[peers[i].Node] = theirs[i] ?? new StrongPeerAnswer(false, "no answer");
        }

        foreach (var (node, answer) in answers)
        {
            if (!answer.Ok)
            {
                LogChangeWaits(_logger, request.DatabaseName, route, node, answer.Reason);
                return null;
            }
        }

        return answers;
    }

    private async ValueTask<ChangeClaim?> ClaimAsync(DatabaseInfo database, string consistency, CancellationToken cancellationToken)
    {
        var key = KeyOf(database.ProjectId, database.Id, null);
        if (await _owners!.GetChangeAsync(key, cancellationToken).ConfigureAwait(false) is not { } seen
            || (seen.Change is { State: StrongChangeStates.Preparing, Beat: var beat } && _time.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(beat) < TimeSpan.FromMinutes(1))
            || seen.Change?.CommittedEpoch > database.ConsistencyEpoch)
        {
            return null;
        }

        var change = new StrongChange(
            Math.Max(seen.Change?.Epoch ?? 0, database.ConsistencyEpoch) + 1, StrongChangeStates.Preparing, consistency, _config.Node, _time.GetUtcNow().ToUnixTimeMilliseconds(),
            database.ConsistencyEpoch, database.Consistency, _incarnation);
        return await _owners.SwapChangeAsync(key, change, seen.Revision, cancellationToken).ConfigureAwait(false) is { } written && written.Change == change
            ? new ChangeClaim(key, change, written.Revision)
            : null;
    }

    private async Task BeatAsync(ChangeClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(BeatEvery, _time, cancellationToken).ConfigureAwait(false);
                var next = claim.Change with { Beat = _time.GetUtcNow().ToUnixTimeMilliseconds() };
                if (await _owners!.SwapChangeAsync(claim.Key, next, claim.Revision, CancellationToken.None).ConfigureAwait(false) is not { } seen)
                {
                    continue;
                }

                if (seen.Change is not { State: StrongChangeStates.Preparing } current || current.Epoch != claim.Change.Epoch)
                {
                    return;
                }

                claim.Change = current;
                claim.Revision = seen.Revision;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
    }

    private async ValueTask<StrongChange?> DecideAsync(ChangeClaim claim, StrongChange wanted, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await _owners!.SwapChangeAsync(claim.Key, wanted with { Beat = claim.Change.Beat }, claim.Revision, cancellationToken).ConfigureAwait(false) is { Change: { } seen } found)
            {
                if (seen.Epoch != wanted.Epoch || seen.State is not StrongChangeStates.Preparing)
                {
                    return seen;
                }

                claim.Change = seen;
                claim.Revision = found.Revision;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), _time, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async ValueTask<StrongChangeOutcome> RecordAsync(DatabaseInfo database, string consistency, long epoch, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            switch (await _systemStore.RecordConsistencyAsync(database, consistency, epoch, cancellationToken).ConfigureAwait(false))
            {
                case DatabaseInfo changed:
                    if (Alone)
                    {
                        Note(changed);
                    }

                    return new StrongChanged(changed);
                case SystemNotFound missing:
                    return new StrongNotChanged(missing.Message);
                case SystemStorageError error when attempt >= 5:
                    return new StrongNotChanged($"The change is decided and finishes by itself, but it could not be recorded yet: {error.Message}");
                case SystemStorageError:
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), _time, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    [LoggerMessage(7671, LogLevel.Information, "Changing database {Database} waits at step {Step} for {Node}: {Reason}")]
    private static partial void LogChangeWaits(ILogger logger, string database, string step, string node, string reason);
}
