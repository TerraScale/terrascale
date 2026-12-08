using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private long _stallSeq = -1;
    private long _stallAt;
    private long _epoch = -1;

    private void Invalidate(long restoreEpoch, long seq)
    {
        _epoch = restoreEpoch;
        _restoreGen++;
        _notifiedSeq = seq;
        _broadcastSeq = -1;
        _awaiting.Clear();
        _dependenciesStale = true;
        foreach (var query in _queries.Values)
        {
            ClearDirty(query);
            query.ChangedSeq = 0;
        }

        MarkAllDirty(0, force: true);
        ReleaseSeqWaiter();
    }

    private bool Unannounced(LiveWatermark watermark)
    {
        if (_epoch < 0)
        {
            _epoch = watermark.RestoreEpoch;
            return false;
        }

        if (watermark.RestoreEpoch == _epoch)
        {
            return false;
        }

        Invalidate(watermark.RestoreEpoch, watermark.Seq);
        return true;
    }

    private LiveWatermark? Synthetic(LiveTick tick)
    {
        lock (_lock)
        {
            if (tick.Prompt is null || tick.Members.Count > 0 || tick.Unresolved.Count > 0 || _broadcastSeq < 0 || _restoreGen != tick.RestoreGen || (WatermarkPending && _timeProvider.GetTimestamp() >= WatermarkDue()) || _watermark is not { } last)
            {
                return null;
            }

            tick.Synthetic = true;
            return Notified(last);
        }
    }

    private LiveWatermark Notified(LiveWatermark last)
    {
        if (_notifiedSeq <= last.Seq)
        {
            return last;
        }

        var vector = new Dictionary<string, long>(last.VersionVector, StringComparer.Ordinal) { [last.NodeId] = _notifiedSeq };
        return last with { Seq = _notifiedSeq, VersionVector = vector };
    }

    private LiveWatermark Clamp(LiveWatermark cut)
    {
        if (_notifiedSeq >= cut.Seq)
        {
            return cut;
        }

        if (_watermark is { } last && last.RestoreEpoch == cut.RestoreEpoch && string.Equals(last.NodeId, cut.NodeId, StringComparison.Ordinal))
        {
            return Notified(last);
        }

        _notifiedSeq = cut.Seq;
        MarkAllDirty(cut.Seq);
        return cut;
    }

    private bool Covered(LiveStreamSession stream, long seq)
    {
        foreach (var query in stream.Shared)
        {
            if (query.CurrentThrough is not { } through || through.RestoreEpoch != _epoch || through.Seq < seq)
            {
                return false;
            }
        }

        return true;
    }

    private bool HoldsOtherEpoch(LiveStreamSession stream)
    {
        foreach (var query in stream.Shared)
        {
            if (query.CurrentThrough is { } through && through.RestoreEpoch != _epoch)
            {
                return true;
            }
        }

        return false;
    }

    private HashSet<LiveStreamSession>? Answer(HashSet<LiveStreamSession>? notify)
    {
        List<LiveStreamSession>? done = null;
        foreach (var (stream, target) in _awaiting)
        {
            if (!_streams.Contains(stream) || Covered(stream, target))
            {
                (done ??= []).Add(stream);
            }
        }

        if (done is null)
        {
            return notify;
        }

        notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
        foreach (var stream in done)
        {
            _awaiting.Remove(stream);
            if (_streams.Contains(stream))
            {
                notify.Add(stream);
            }
        }

        return notify;
    }

    private bool Stalled()
    {
        var now = _timeProvider.GetTimestamp();
        if (_notifiedSeq != _stallSeq)
        {
            _stallSeq = _notifiedSeq;
            _stallAt = now;
            return false;
        }

        return now - _stallAt >= Ticks(_config.MaxTickInterval);
    }
}
