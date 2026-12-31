using System.Diagnostics.CodeAnalysis;

namespace TerraScale.Engine.Storage;

public sealed partial class DbLeaseSlot
{
    private readonly Lock _closingSpares = new();
    private bool _closesSpares;
    private bool _resting;

    internal bool IsResting => Volatile.Read(ref _resting);

    internal void WakeUp() => Volatile.Write(ref _resting, false);

    internal bool WakesUp()
    {
        WakeUp();
        return true;
    }

    internal bool TryRest(Func<bool> stillQuiet)
    {
        lock (_closingSpares)
        {
            Volatile.Write(ref _closesSpares, true);
            try
            {
                if (!TryTransitionToEvicting())
                {
                    return false;
                }

                try
                {
                    if (!stillQuiet())
                    {
                        return false;
                    }

                    CloseSpareConnections();
                    return true;
                }
                finally
                {
                    CancelEvicting();
                }
            }
            finally
            {
                Volatile.Write(ref _closesSpares, false);
            }
        }
    }

    private bool WaitWhileClosingSpares()
    {
        if (Volatile.Read(ref _closesSpares))
        {
            lock (_closingSpares)
            {
                return true;
            }
        }

        return (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0;
    }

    private void CloseSpareConnections()
    {
        var kept = Interlocked.Exchange(ref _rawWriter, null);
        for (var i = 0; i < _rawPool.Length; i++)
        {
            var entry = Interlocked.Exchange(ref _rawPool[i], null);
            if (kept is null)
            {
                kept = entry;
            }
            else
            {
                entry?.Dispose();
            }
        }

        Interlocked.Exchange(ref _fastLive, null)?.Connection.Dispose();
        lock (_poolLock)
        {
            while (_overflowCount > 0)
            {
                _overflowPool[--_overflowCount]?.Connection.Dispose();
                _overflowPool[_overflowCount] = null;
            }
        }

        SqliteAdapter.ClearPool(Path);
        if (kept is { ForWrites: true })
        {
            _rawWriter = kept;
        }
        else
        {
            _rawPool[0] = kept;
        }

        Volatile.Write(ref _resting, true);
    }

    private bool TryPopKeptWriter([NotNullWhen(true)] out RawHotEntry? entry)
    {
        entry = IsResting ? Interlocked.Exchange(ref _rawWriter, null) : null;
        if (entry is null)
        {
            return false;
        }

        if (IsRawEntryReusable(entry))
        {
            SyncRawSchemaVersion(entry);
            return true;
        }

        entry.Dispose();
        entry = null;
        return false;
    }

    private RawHotEntry? TakeKeptForWrites()
    {
        if (!IsResting || !TryPopRawLive(out var entry))
        {
            return null;
        }

        if (!entry.ForWrites)
        {
            entry.State.DisposeAllStatements();
            entry.ForWrites = SqliteAdapter.TryPrepareForWrites(entry.Handle);
        }

        if (entry.ForWrites)
        {
            return entry;
        }

        entry.Dispose();
        return null;
    }
}
