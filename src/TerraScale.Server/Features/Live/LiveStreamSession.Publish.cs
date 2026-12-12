using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveStreamSession
{
    private async ValueTask<bool> PublishAsync(SseClient sse, LiveDatastarFormatter? datastar, CancellationToken cancellationToken)
    {
        if (_database is not { } database)
        {
            return true;
        }

        var initial = !_initialSent;
        var view = database.Read(this, initial && _timeProvider.GetElapsedTime(_openedTime) < _config.FirstFrameWait ? _openedAt : null);
        if (!view.EpochCurrent)
        {
            return true;
        }

        _held = Withhold(view);
        var updates = Compute(view, initial);
        if (updates is null)
        {
            return true;
        }

        if (initial)
        {
            _initialSent = true;
            database.Opened(this);
        }

        return datastar is null
            ? await PublishJsonAsync(sse, view, updates, initial, cancellationToken)
            : await PublishDatastarAsync(sse, datastar, view, updates, cancellationToken);
    }

    private async ValueTask<bool> PublishJsonAsync(SseClient sse, LiveView view, List<LiveQueryUpdate> updates, bool initial, CancellationToken cancellationToken)
    {
        var queries = new List<LiveFrameQuery>(updates.Count);
        var pending = new List<int>(updates.Count);
        var cursor = 0;
        foreach (var update in updates)
        {
            while (cursor < _slots.Length && !ReferenceEquals(_slots[cursor].Alias, update.Alias))
            {
                cursor++;
            }

            if (update.Error is { } error)
            {
                if (!await SendErrorAsync(sse, update.Alias, error, cancellationToken))
                {
                    return false;
                }
            }
            else if (update.Delta is { } delta && cursor < _slots.Length)
            {
                queries.Add(new LiveFrameQuery(update.Alias, delta));
                pending.Add(cursor);
            }
        }

        var held = Hold(view, pending);
        var streamId = initial ? Id : null;
        if (_request.Plan.MaxEventBytes is not { } limit)
        {
            Release(view, held, pending, 0, pending.Count);
            var (watermark, cuts) = CutsOf(view, held);
            var changed = initial || queries.Count > 0;
            return !(changed || !LiveWire.SameWatermark(_sentWatermark, watermark) || CutsChanged(cuts))
                || await SendLiveFrameAsync(sse, watermark, cuts, streamId, queries, changed, cancellationToken);
        }

        var all = (LiveWatermark?[])held.Clone();
        Release(view, all, pending, 0, pending.Count, commit: false);
        var (fullWatermark, fullCuts) = CutsOf(view, all);
        var anyChange = initial || queries.Count > 0;
        if (!anyChange && LiveWire.SameWatermark(_sentWatermark, fullWatermark) && !CutsChanged(fullCuts))
        {
            return true;
        }

        var build = LiveWire.BuildFrame(fullWatermark, fullCuts, streamId, queries);
        if (LiveWire.EventBytes(LiveEvents.Live, LiveWire.EventId(fullWatermark), build.Buffer.WrittenCount) + sse.PendingRetryBytes <= limit)
        {
            Release(view, held, pending, 0, pending.Count);
            return await SendFrameUtf8Async(sse, fullWatermark, fullCuts, build.Buffer.WrittenMemory, anyChange, cancellationToken);
        }

        var fullHead = LiveWire.EmptyFrameBytes(fullWatermark, fullCuts, streamId);
        var fits = new List<int>(pending.Count);
        var entries = new List<LiveFrameEntry>(pending.Count);
        for (var k = 0; k < pending.Count; k++)
        {
            var alone = (LiveWatermark?[])held.Clone();
            Release(view, alone, pending, k, k + 1, commit: false);
            var (watermark, cuts) = CutsOf(view, alone);
            var head = Math.Max(fullHead, LiveWire.EmptyFrameBytes(watermark, cuts, streamId));
            if (LiveWire.EventBytes(LiveEvents.Live, LiveWire.EventId(watermark), head + LiveWire.EntryBytes(build.Entries[k], first: true)) + sse.PendingRetryBytes <= limit)
            {
                fits.Add(pending[k]);
                entries.Add(build.Entries[k]);
            }
            else if (!await RejectOversizeAsync(sse, pending[k], limit, cancellationToken))
            {
                return false;
            }
            else
            {
                held[pending[k]] = null;
            }
        }

        return await PublishSplitAsync(sse, view, held, fits, [.. entries], streamId, initial, limit, cancellationToken);
    }

    private async ValueTask<bool> PublishSplitAsync(
        SseClient sse,
        LiveView view,
        LiveWatermark?[] held,
        List<int> pending,
        LiveFrameEntry[] entries,
        string? streamId,
        bool initial,
        long limit,
        CancellationToken cancellationToken)
    {
        var next = 0;
        var sent = false;
        while (next < entries.Length)
        {
            var take = 0;
            long bytes = 0;
            LiveWatermark? frameWatermark = null;
            IReadOnlyList<LiveCut> frameCuts = [];
            for (var end = next; end < entries.Length; end++)
            {
                var trial = (LiveWatermark?[])held.Clone();
                Release(view, trial, pending, next, end + 1, commit: false);
                var (watermark, cuts) = CutsOf(view, trial);
                var entryBytes = bytes + LiveWire.EntryBytes(entries[end], first: end == next);
                var total = LiveWire.EventBytes(LiveEvents.Live, LiveWire.EventId(watermark), LiveWire.EmptyFrameBytes(watermark, cuts, streamId) + entryBytes) + sse.PendingRetryBytes;
                if (total > limit)
                {
                    break;
                }

                take = end - next + 1;
                bytes = entryBytes;
                frameWatermark = watermark;
                frameCuts = cuts;
            }

            if (frameWatermark is null)
            {
                if (!await RejectOversizeAsync(sse, pending[next], limit, cancellationToken))
                {
                    return false;
                }

                held[pending[next]] = null;
                next++;
                continue;
            }

            Release(view, held, pending, next, next + take);
            if (!await SendAssembledFrameAsync(sse, frameWatermark, frameCuts, streamId, entries[next..(next + take)], countFrame: true, cancellationToken))
            {
                return false;
            }

            streamId = null;
            sent = true;
            next += take;
        }

        var (finalWatermark, finalCuts) = CutsOf(view, held);
        return !((initial && !sent) || !LiveWire.SameWatermark(_sentWatermark, finalWatermark) || CutsChanged(finalCuts))
            || await SendLiveFrameAsync(sse, finalWatermark, finalCuts, streamId, [], initial && !sent, cancellationToken);
    }

    private async ValueTask<bool> RejectOversizeAsync(SseClient sse, int index, long limit, CancellationToken cancellationToken)
    {
        var slot = _slots[index];
        var error = LiveWire.EventTooLarge(limit);
        var repeated = slot.Cleared is { } previous
            && string.Equals(previous.Code, error.Code, StringComparison.Ordinal)
            && string.Equals(previous.Message, error.Message, StringComparison.Ordinal);
        slot.Snapshot = null;
        slot.Error = error;
        slot.Through = null;
        slot.Rows = 0;
        slot.Bytes = 0;
        return repeated || await SendErrorAsync(sse, slot.Alias, error, cancellationToken);
    }

    private async ValueTask<bool> PublishDatastarAsync(SseClient sse, LiveDatastarFormatter datastar, LiveView view, List<LiveQueryUpdate> updates, CancellationToken cancellationToken)
    {
        var (watermark, _) = CutsOf(view, Hold(view, []));
        var eventId = LiveWire.EventId(watermark);
        if (datastar.Build(updates) is not { } signals)
        {
            return true;
        }

        var lines = signals.ReplaceLineEndings("\n").Split('\n');
        var payload = new string[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            payload[i] = "signals " + lines[i];
        }

        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventAsync(DatastarWriter.PatchSignalsEvent, payload, eventId, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        _request.Options.Usage.AddFrame(LiveWire.FrameBytes(DatastarWriter.PatchSignalsEvent, eventId, "signals " + signals));
        if (sse.IsClosed)
        {
            return false;
        }

        _sentWatermark = watermark;
        return true;
    }

    private LiveWatermark?[] Hold(LiveView view, List<int> pending)
    {
        var held = new LiveWatermark?[_slots.Length];
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Error is not null || slot.Snapshot is null)
            {
                slot.Through = null;
                continue;
            }

            if (!pending.Contains(i) && !_held[i])
            {
                slot.Through = view.Through[i];
            }

            held[i] = slot.Through;
        }

        return held;
    }

    private void Release(LiveView view, LiveWatermark?[] held, List<int> pending, int from, int to, bool commit = true)
    {
        for (var k = from; k < to; k++)
        {
            var index = pending[k];
            if (_slots[index].Error is not null)
            {
                continue;
            }

            held[index] = view.Through[index];
            if (commit)
            {
                _slots[index].Through = held[index];
            }
        }
    }

    private (LiveWatermark Watermark, IReadOnlyList<LiveCut> Cuts) CutsOf(LiveView view, LiveWatermark?[] held)
    {
        LiveWatermark? lowest = null;
        for (var i = 0; i < held.Length; i++)
        {
            if (held[i] is { } cut && (lowest is null || LiveWire.Older(cut, lowest)))
            {
                lowest = cut;
            }
        }

        if (lowest is null)
        {
            for (var i = 0; i < view.Through.Count; i++)
            {
                if (view.Through[i] is { } cut && (lowest is null || LiveWire.Older(cut, lowest)))
                {
                    lowest = cut;
                }
            }

            return (lowest ?? _sentWatermark ?? _registry.EmptyWatermark, []);
        }

        var watermark = LiveWire.Lowest(lowest, held);
        List<LiveCut>? cuts = null;
        for (var i = 0; i < held.Length; i++)
        {
            if (held[i] is { } cut && !ReferenceEquals(cut, watermark) && !LiveWire.SameWatermark(cut, watermark))
            {
                (cuts ??= []).Add(new LiveCut(_slots[i].Alias, cut));
            }
        }

        return (watermark, cuts is null ? [] : cuts);
    }

    private bool CutsChanged(IReadOnlyList<LiveCut> cuts)
    {
        var next = 0;
        foreach (var slot in _slots)
        {
            var advertised = next < cuts.Count && ReferenceEquals(cuts[next].Alias, slot.Alias) ? cuts[next++].Through : null;
            if (advertised is null ? slot.Advertised is not null : !LiveWire.SameWatermark(slot.Advertised, advertised))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<bool> SendLiveFrameAsync(
        SseClient sse,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameQuery> queries,
        bool countFrame,
        CancellationToken cancellationToken)
    {
        var eventId = LiveWire.EventId(watermark);
        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        long bytes;
        try
        {
            bytes = await LiveWire.SendLiveFrameAsync(sse, watermark, cuts, streamId, queries, eventId, linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return CompleteFrameSend(sse, watermark, cuts, bytes, countFrame);
    }

    private async ValueTask<bool> SendAssembledFrameAsync(
        SseClient sse,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameEntry> entries,
        bool countFrame,
        CancellationToken cancellationToken)
    {
        var eventId = LiveWire.EventId(watermark);
        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        long bytes;
        try
        {
            bytes = await LiveWire.SendAssembledFrameAsync(sse, watermark, cuts, streamId, entries, eventId, linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return CompleteFrameSend(sse, watermark, cuts, bytes, countFrame);
    }

    private async ValueTask<bool> SendFrameUtf8Async(
        SseClient sse,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        ReadOnlyMemory<byte> dataUtf8,
        bool countFrame,
        CancellationToken cancellationToken)
    {
        var eventId = LiveWire.EventId(watermark);
        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventUtf8Async(LiveEvents.Live, dataUtf8, eventId, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return CompleteFrameSend(sse, watermark, cuts, LiveWire.EventBytes(LiveEvents.Live, eventId, dataUtf8.Length), countFrame);
    }

    private bool CompleteFrameSend(SseClient sse, LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, long bytes, bool countFrame)
    {
        RecordUsage(bytes, countFrame);
        if (sse.IsClosed)
        {
            return false;
        }

        _sentWatermark = watermark;
        var next = 0;
        foreach (var slot in _slots)
        {
            slot.Advertised = next < cuts.Count && ReferenceEquals(cuts[next].Alias, slot.Alias) ? cuts[next++].Through : null;
        }

        return true;
    }

    private async ValueTask<bool> SendErrorAsync(SseClient sse, string alias, LiveQueryError error, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(_config.SlowClientFlushTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        long bytes;
        try
        {
            bytes = await LiveWire.SendErrorAsync(sse, alias, error, linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        RecordUsage(bytes, countFrame: true);
        return !sse.IsClosed;
    }

    private void RecordUsage(long bytes, bool countFrame)
    {
        if (countFrame)
        {
            _request.Options.Usage.AddFrame(bytes);
        }
        else
        {
            _request.Options.Usage.AddBytes(bytes);
        }
    }
}
