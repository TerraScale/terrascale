namespace TerraScale.Sdk;

public sealed partial class LiveClient
{
    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoStreamHeaders = [];

    private readonly List<PendingMutation> _settling = [];

    private string? _streamId;

    internal IReadOnlyList<KeyValuePair<string, string>> StreamHeaders()
    {
        string? streamId;
        lock (_gate)
        {
            streamId = _streamId;
        }
        return streamId is null ? NoStreamHeaders : [new(LiveWire.StreamHeader, streamId)];
    }

    internal void AwaitSettle(PendingMutation pending)
    {
        bool closed;
        lock (_gate)
        {
            closed = _terminated || Volatile.Read(ref _disposeState) != 0;
            if (!closed)
            {
                _settling.Add(pending);
            }
        }
        if (closed)
        {
            pending.Settled.TrySetResult(false);
            return;
        }
        EvaluateSettled();
    }

    internal void ForgetSettle(PendingMutation pending)
    {
        lock (_gate)
        {
            _settling.Remove(pending);
        }
    }

    private static void AbortSettling(List<PendingMutation> settling)
    {
        foreach (var pending in settling)
        {
            pending.Settled.TrySetResult(false);
        }
    }

    private void EvaluateSettled()
    {
        List<PendingMutation> waiting;
        List<LiveQueryCore> cores;
        lock (_gate)
        {
            if (_settling.Count == 0)
            {
                return;
            }
            waiting = [.. _settling];
            cores = [.. _queries];
        }
        var positions = new List<LiveWatermark?>(cores.Count);
        foreach (var core in cores)
        {
            if (core.Health() is { HoldsSettle: true } health)
            {
                positions.Add(health.Position);
            }
        }
        List<PendingMutation>? settled = null;
        foreach (var pending in waiting)
        {
            if (pending.Settled.Task.IsCompleted || Covered(pending, positions))
            {
                (settled ??= []).Add(pending);
            }
        }
        if (settled is null)
        {
            return;
        }
        lock (_gate)
        {
            foreach (var pending in settled)
            {
                _settling.Remove(pending);
            }
        }
        foreach (var pending in settled)
        {
            pending.Settled.TrySetResult(true);
        }
    }

    private static bool Covered(PendingMutation pending, List<LiveWatermark?> positions)
    {
        if (pending.Bookmark is not { } bookmark)
        {
            return true;
        }
        foreach (var position in positions)
        {
            if (position is null || !position.Covers(bookmark))
            {
                return false;
            }
        }
        return true;
    }
}
