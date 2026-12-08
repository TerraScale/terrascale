using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private long _stallSeq = -1;
    private long _stallAt;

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
