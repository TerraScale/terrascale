namespace TerraScale.Engine.Replication;

public sealed class HybridLogicalClock(TimeProvider timeProvider)
{
    private const int LogicalBits = 16;
    private const long LogicalMask = 0xFFFF;

    private readonly Lock _gate = new();
    private long _lastPhysicalMs;
    private long _lastLogical;

    public static long PhysicalMs(long hlc) => hlc >> LogicalBits;

    public long Next() => Next(timeProvider.GetUtcNow().ToUnixTimeMilliseconds());

    public long Next(long nowMs)
    {
        lock (_gate)
        {
            if (nowMs > _lastPhysicalMs)
            {
                _lastPhysicalMs = nowMs;
                _lastLogical = 0;
            }
            else
            {
                Advance(_lastPhysicalMs, _lastLogical + 1);
            }
            return Pack();
        }
    }

    public long NextBatch(int count, long nowMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(count, 0);
        lock (_gate)
        {
            var firstHlc = nowMs > _lastPhysicalMs ? (nowMs << LogicalBits) : (Pack() + 1);
            var lastHlc = firstHlc + (count - 1L);
            _lastPhysicalMs = lastHlc >> LogicalBits;
            _lastLogical = lastHlc & LogicalMask;
            return firstHlc;
        }
    }

    public long Observe(long remoteHlc)
    {
        var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var remoteMs = remoteHlc >> LogicalBits;
        var remoteLogical = remoteHlc & LogicalMask;
        lock (_gate)
        {
            var maxMs = Math.Max(nowMs, Math.Max(_lastPhysicalMs, remoteMs));
            var logical = 0L;
            if (maxMs == _lastPhysicalMs && maxMs == remoteMs)
            {
                logical = Math.Max(_lastLogical, remoteLogical) + 1;
            }
            else if (maxMs == _lastPhysicalMs)
            {
                logical = _lastLogical + 1;
            }
            else if (maxMs == remoteMs)
            {
                logical = remoteLogical + 1;
            }
            Advance(maxMs, logical);
            return Pack();
        }
    }

    public long Current()
    {
        lock (_gate)
        {
            return Pack();
        }
    }

    public void SeedFrom(long persistedHlc)
    {
        lock (_gate)
        {
            if (persistedHlc > Pack())
            {
                _lastPhysicalMs = persistedHlc >> LogicalBits;
                _lastLogical = persistedHlc & LogicalMask;
            }
        }
    }

    private void Advance(long physicalMs, long logical)
    {
        if (logical > LogicalMask)
        {
            _lastPhysicalMs = physicalMs + 1;
            _lastLogical = 0;
            return;
        }
        _lastPhysicalMs = physicalMs;
        _lastLogical = logical;
    }

    private long Pack() => (_lastPhysicalMs << LogicalBits) | (_lastLogical & LogicalMask);
}
