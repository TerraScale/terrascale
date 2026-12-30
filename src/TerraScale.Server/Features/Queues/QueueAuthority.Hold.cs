using System.Collections.Concurrent;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    internal const string MovingCode = "queue_moving";
    internal const string MovingDetail = "The queues of this database are moving to another server. Nothing was stored or delivered; send the request again.";
    private const string FirstHop = "1";
    private const string SecondHop = "2";
    private const int MaxHeldCalls = 2_000;
    private const int MaxHeldCallsPerProject = 200;
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HandoverIsRecent = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _settled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _heldByProject = new(StringComparer.Ordinal);
    private readonly Lock _holdGate = new();
    private int _held;

    internal async ValueTask<string?> OwnerAfterHandoverAsync(DatabaseInfo database, CancellationToken cancellationToken) =>
        (await ResolveOwnerAsync(database, changes: true, cancellationToken).ConfigureAwait(false)).Owner;

    private async ValueTask<(string? Owner, bool Waited)> ResolveOwnerAsync(DatabaseInfo database, bool changes, CancellationToken cancellationToken)
    {
        if (_nats is null || database.IsStrong || database.IsPlatform || IsSingleServerDatabase(database))
        {
            return (await OwnerAsync(database, cancellationToken).ConfigureAwait(false), false);
        }
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        if (!IsHandoverUnderWay(dbKey))
        {
            var owner = await OwnerAsync(database, cancellationToken).ConfigureAwait(false);
            var here = string.Equals(owner, _config.Node, StringComparison.Ordinal);
            var retiring = here && changes && !TakesQueues;
            if (!retiring && owner is not null && (!here || IsDbOwnedWithActiveLease(dbKey, out _, out _, requireNotDraining: true))) { return (owner, false); }
            if (!IsHandoverUnderWay(dbKey) && !(retiring && RetirementIsRecent)) { return (retiring ? null : owner, false); }
        }
        EnqueueDrive(dbKey);
        if (!TryHold(database.ProjectId)) { return (null, false); }
        try
        {
            var settled = _settled.GetOrAdd(dbKey, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (IsHandoverUnderWay(dbKey) || (changes && RetirementIsRecent && IsOwnedHere(dbKey)))
            {
                await settled.Task.WaitAsync(HoldLimit, _time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (TimeoutException) { return (null, true); }
        finally { EndHold(database.ProjectId); }
        var next = await OwnerAsync(database, cancellationToken).ConfigureAwait(false);
        return (changes && !TakesQueues && string.Equals(next, _config.Node, StringComparison.Ordinal) ? null : next, true);
    }

    private bool IsOwnedHere(string dbKey) =>
        _dbOwners.TryGetValue(dbKey, out var cached) && string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal);

    private IResult NothingStored(HttpContext context, DatabaseInfo database, bool waited)
    {
        if (IsSingleServerDatabase(database)) { return UnavailableWithRetry(context, database); }
        context.Response.Headers.RetryAfter = waited ? "1" : "2";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, MovingCode, MovingDetail);
    }

    private bool IsHandoverUnderWay(string dbKey) =>
        _dbOwners.TryGetValue(dbKey, out var cached)
        && cached.MovingSince != 0
        && _time.GetElapsedTime(cached.MovingSince) < HandoverIsRecent;

    private bool MayPassOn(string hop, string dbKey) =>
        hop.Length == 0 || (string.Equals(hop, FirstHop, StringComparison.Ordinal) && HasJustLeft(dbKey));

    private bool HasJustLeft(string dbKey) =>
        _dbOwners.TryGetValue(dbKey, out var cached)
        && cached.LeftAt != 0
        && _time.GetElapsedTime(cached.LeftAt) < HandoverIsRecent;

    private CachedOwner WithTimes(CachedOwner? before, CachedOwner next)
    {
        if (ReferenceEquals(before, next)) { return next; }
        var moving = next.Draining || !QueueOwnerEncoding.IsServing(next.Payload);
        var sameTerm = before is not null && before.Payload.Term == next.Payload.Term;
        var mine = string.Equals(next.Payload.Owner, _config.Node, StringComparison.Ordinal);
        var wasMine = before is not null && string.Equals(before.Payload.Owner, _config.Node, StringComparison.Ordinal);
        return next with
        {
            MovingSince = !moving ? 0 : sameTerm && before!.MovingSince != 0 ? before.MovingSince : _time.GetTimestamp(),
            LeftAt = mine ? 0 : wasMine ? _time.GetTimestamp() : before?.LeftAt ?? 0,
        };
    }

    private void AnnounceSettled(string dbKey)
    {
        if (_dbOwners.TryGetValue(dbKey, out var cached) && cached.MovingSince == 0 && (TakesQueues || !IsOwnedHere(dbKey)) && _settled.TryRemove(dbKey, out var settled))
        {
            settled.TrySetResult();
        }
    }

    private bool TryHold(string projectId)
    {
        lock (_holdGate)
        {
            var ofProject = _heldByProject.GetValueOrDefault(projectId);
            if (_held >= MaxHeldCalls || ofProject >= MaxHeldCallsPerProject) { return false; }
            _held++;
            _heldByProject[projectId] = ofProject + 1;
            return true;
        }
    }

    private void EndHold(string projectId)
    {
        lock (_holdGate)
        {
            _held--;
            var left = _heldByProject[projectId] - 1;
            if (left == 0) { _heldByProject.Remove(projectId); }
            else { _heldByProject[projectId] = left; }
        }
    }
}
