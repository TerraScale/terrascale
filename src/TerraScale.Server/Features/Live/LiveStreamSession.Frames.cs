using TerraScale.Endpoints;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveStreamSession
{

    private List<LiveQueryUpdate>? Compute(LiveView view, bool initial)
    {
        var slots = _slots;
        if (initial)
        {
            if (!view.Settled)
            {
                return null;
            }

            for (var i = 0; i < view.States.Count; i++)
            {
                if (view.States[i] is null || _held[i])
                {
                    return null;
                }
            }
        }

        var changed = new bool[slots.Length];
        long rows = 0;
        long bytes = 0;
        for (var i = 0; i < slots.Length; i++)
        {
            changed[i] = view.States[i] is { } state && (initial || (state.Version != slots[i].Sent?.Version && !_held[i]));
            if (!changed[i])
            {
                rows += slots[i].Rows;
                bytes += slots[i].Bytes;
            }
        }

        var updates = new List<LiveQueryUpdate>();
        for (var i = 0; i < slots.Length; i++)
        {
            if (!changed[i] || view.States[i] is not { } state)
            {
                continue;
            }

            var slot = slots[i];
            var previousState = slot.Sent;
            var previous = slot.Snapshot;
            slot.Sent = state;
            var accepted = state.Outcome switch
            {
                LiveQuerySnapshot when rows + state.Rows > _config.MaxMaterializedRowsPerStream
                    || bytes + state.EstimatedBytes > _config.MaxRetainedBytesPerStream => Fail(slot, previous, BudgetExceeded(), updates),
                LiveQuerySnapshot snapshot => Advance(slot, previousState, previous, state, snapshot, initial, _request.Plan.Snapshots, updates),
                LiveQueryError error => Fail(slot, previous, error, updates),
            };
            if (accepted)
            {
                rows += state.Rows;
                bytes += state.EstimatedBytes;
            }

            if (initial)
            {
                slot.Resume = null;
            }
        }

        return updates;
    }

    private bool[] Withhold(LiveView view)
    {
        var held = new bool[_slots.Length];
        if (view.Split)
        {
            return held;
        }

        long[]? fresh = null;
        var grew = true;
        while (grew)
        {
            grew = false;
            for (var i = 0; i < _slots.Length; i++)
            {
                if (held[i] || view.Changed[i] < 0 || view.States[i] is not { } state || state.Version == _slots[i].Sent?.Version)
                {
                    continue;
                }

                for (var j = 0; j < _slots.Length; j++)
                {
                    if (j != i && (fresh is null ? view.Fresh[j] : fresh[j]) < view.Changed[i])
                    {
                        fresh ??= [.. view.Fresh];
                        held[i] = true;
                        fresh[i] = _slots[i].Snapshot is null ? long.MaxValue : _slots[i].Through?.Seq ?? -1;
                        grew = true;
                        break;
                    }
                }
            }
        }

        return held;
    }

    private static bool Advance(
        Slot slot,
        LiveQueryState? previousState,
        LiveQuerySnapshot? previous,
        LiveQueryState state,
        LiveQuerySnapshot snapshot,
        bool initial,
        bool snapshots,
        List<LiveQueryUpdate> updates)
    {
        var delta = snapshots
            ? FullResult(initial ? null : previous, snapshot)
            : initial
                ? LiveOrderDiffer.ComputeDelta(null, snapshot, slot.Resume)
                : slot.Shared.DeltaFrom(previousState, previous, state, snapshot);
        var cleared = slot.Error is not null;
        slot.Cleared = slot.Error;
        slot.Snapshot = snapshot;
        slot.Error = null;
        slot.Rows = state.Rows;
        slot.Bytes = state.EstimatedBytes;
        if (delta is not null || cleared)
        {
            updates.Add(new LiveQueryUpdate(slot.Alias, slot.Spec, delta, previous, snapshot, null, cleared));
        }

        return true;
    }

    private static LiveQueryDelta? FullResult(LiveQuerySnapshot? previous, LiveQuerySnapshot snapshot) =>
        previous is not null && string.Equals(previous.Digest, snapshot.Digest, StringComparison.Ordinal)
            ? null
            : new LiveQueryDelta(snapshot.Digest, true, [], snapshot.Rows, [], [], snapshot.Total, snapshot.AggregateRows);

    private static bool Fail(Slot slot, LiveQuerySnapshot? previous, LiveQueryError error, List<LiveQueryUpdate> updates)
    {
        var transitioned = slot.Error is not { } current
            || !string.Equals(current.Code, error.Code, StringComparison.Ordinal)
            || !string.Equals(current.Message, error.Message, StringComparison.Ordinal);
        slot.Snapshot = null;
        slot.Error = error;
        slot.Through = null;
        slot.Rows = 0;
        slot.Bytes = 0;
        if (transitioned)
        {
            updates.Add(new LiveQueryUpdate(slot.Alias, slot.Spec, null, previous, null, error, false));
        }

        return false;
    }

    private LiveQueryError BudgetExceeded() => new(
        LiveErrorCodes.LimitExceeded,
        $"This live stream would hold more than {_config.MaxMaterializedRowsPerStream} rows or {_config.MaxRetainedBytesPerStream} bytes; narrow the query or split it across streams.",
        Retryable: false);

    private async Task HeartbeatAsync(SseClient sse, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_config.HeartbeatInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await sse.CommentAsync("heartbeat", cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    private async Task MaintainAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var reauthTimer = new PeriodicTimer(_config.ReauthorizeInterval, _timeProvider);
            using var usageTimer = new PeriodicTimer(_config.UsageFlushInterval, _timeProvider);
            var requests = _reauthorize.Reader;
            Task<bool>? reauth = null;
            Task<bool>? usage = null;
            Task<bool>? requested = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                reauth ??= reauthTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                usage ??= usageTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                requested ??= requests.WaitToReadAsync(cancellationToken).AsTask();
                var completed = await Task.WhenAny(reauth, usage, requested);
                cancellationToken.ThrowIfCancellationRequested();
                if (ReferenceEquals(completed, usage))
                {
                    usage = null;
                    _request.Options.Usage?.Flush();
                    continue;
                }

                if (ReferenceEquals(completed, reauth))
                {
                    reauth = null;
                }
                else if (!await requested)
                {
                    return;
                }
                else
                {
                    requested = null;
                    while (requests.TryRead(out _))
                    {
                    }
                }

                if (!await CheckAccessAsync(cancellationToken))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Terminate(LiveEvents.Revoked, _request.Options.RevokeReason);
        }
    }

    private async ValueTask<bool> CheckAccessAsync(CancellationToken cancellationToken)
    {
        if (!await _request.Options.Reauthorize(cancellationToken))
        {
            Terminate(LiveEvents.Revoked, _request.Options.RevokeReason);
            return false;
        }

        if (await _request.Options.QuotaExceeded(cancellationToken))
        {
            Terminate(LiveEvents.Closed, LiveReasons.QuotaExceeded);
            return false;
        }

        return true;
    }
}
