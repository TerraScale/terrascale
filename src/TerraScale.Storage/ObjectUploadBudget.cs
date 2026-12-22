using System.Globalization;

namespace TerraScale.Storage;

public sealed class ObjectUploadBudget : IDisposable
{
    public const string LedgerFileName = "object-uploads.ledger";

    public const long FloorBytes = 4L * 1024 * 1024 * 1024;

    public const long CeilingBytes = 64L * 1024 * 1024 * 1024;

    public const long LocalDataMultiple = 4;

    public const long FloorPuts = 8_192;

    public const long PutsPerDatabase = 8;

    public const long CeilingPuts = 65_536;

    private const long WindowHours = 24;

    private static readonly TimeSpan MeasureInterval = TimeSpan.FromMinutes(1);

    private readonly string _path;
    private readonly Func<LocalDataSize> _measure;
    private readonly Action<ObjectUploadNotice> _notify;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly SortedDictionary<long, ObjectUploadHour> _hours = [];
    private ObjectUploadLedger? _ledger;
    private long? _measuredAt;
    private long _sequence;
    private long _refusedTotal;
    private long _reservedBytes;
    private long _reservedPuts;
    private long _blockedBytes;
    private long _blockedPuts;
    private bool _exhausted;
    private bool _unavailable;
    private bool _disposed;

    public ObjectUploadBudget(
        string dataDirectory,
        Func<LocalDataSize> measure,
        Action<ObjectUploadNotice> notify,
        TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDirectory);
        ArgumentNullException.ThrowIfNull(measure);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _path = Path.Combine(Path.GetFullPath(dataDirectory), LedgerFileName);
        _measure = measure;
        _notify = notify;
        _timeProvider = timeProvider;
    }

    public ObjectUploadUsage Usage
    {
        get
        {
            lock (_lock)
            {
                TryOpen();
                Measure();
                Settle();
                return Describe();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _ledger?.Dispose();
            _ledger = null;
        }
    }

    internal ObjectUploadAdmission Admit(ObjectUploadClass kind, long expectedBytes)
    {
        lock (_lock)
        {
            var open = TryOpen();
            if (kind != ObjectUploadClass.Background)
            {
                return new ObjectUploadLease(this, kind, 0, 0);
            }

            if (!open)
            {
                return RefuseUnrecorded();
            }

            Measure();
            Settle();
            var limit = Limit();
            var bytes = Math.Clamp(expectedBytes, 1, limit.Bytes);
            var puts = bytes <= StorageConfig.DefaultMultipartPartBytes
                ? 1
                : Math.Min((bytes / StorageConfig.DefaultMultipartPartBytes) + 3, limit.Puts);
            var used = Used();
            if (used.Bytes + _reservedBytes + bytes > limit.Bytes || used.Puts + _reservedPuts + puts > limit.Puts)
            {
                return Refuse(bytes, puts);
            }

            _reservedBytes += bytes;
            _reservedPuts += puts;
            return new ObjectUploadLease(this, kind, bytes, puts);
        }
    }

    internal StorageError? Charge(ObjectUploadLease lease, long bytes, bool finalizing)
    {
        lock (_lock)
        {
            var open = TryOpen();
            var customer = lease.Kind == ObjectUploadClass.Customer;
            var bounded = lease.Kind == ObjectUploadClass.Background && !finalizing;
            if (bounded && !open)
            {
                return RefuseUnrecorded();
            }

            var fromLease = Math.Min(lease.Bytes, bytes);
            var putFromLease = Math.Min(lease.Puts, 1);
            var extraBytes = bytes - fromLease;
            var extraPuts = 1 - putFromLease;
            var limit = Limit();
            var used = Used();
            if (bounded
                && ((extraBytes > 0 && used.Bytes + _reservedBytes + extraBytes > limit.Bytes)
                    || (extraPuts > 0 && used.Puts + _reservedPuts + extraPuts > limit.Puts)))
            {
                return Refuse(Math.Max(1, extraBytes), 1);
            }

            var hour = CurrentHour();
            Add(hour, customer, bytes, 1);
            if (!Persist(durable: !customer) && bounded)
            {
                Add(hour, customer, -bytes, -1);
                return RefuseUnrecorded();
            }

            lease.Bytes -= fromLease;
            lease.Puts -= putFromLease;
            _reservedBytes -= fromLease;
            _reservedPuts -= putFromLease;
            return null;
        }
    }

    internal void Refund(ObjectUploadLease lease, long bytes)
    {
        lock (_lock)
        {
            Add(CurrentHour(), lease.Kind == ObjectUploadClass.Customer, -bytes, -1);
            if (lease.Kind == ObjectUploadClass.Background)
            {
                lease.Bytes += bytes;
                lease.Puts++;
                _reservedBytes += bytes;
                _reservedPuts++;
            }

            Persist(durable: false);
        }
    }

    internal void Release(ObjectUploadLease lease)
    {
        lock (_lock)
        {
            _reservedBytes -= lease.Bytes;
            _reservedPuts -= lease.Puts;
            lease.Bytes = 0;
            lease.Puts = 0;
        }
    }

    private static void Add(ObjectUploadHour hour, bool customer, long bytes, long puts)
    {
        if (customer)
        {
            hour.CustomerBytes = Math.Max(0, hour.CustomerBytes + bytes);
            hour.CustomerPuts = Math.Max(0, hour.CustomerPuts + puts);
        }
        else
        {
            hour.Bytes = Math.Max(0, hour.Bytes + bytes);
            hour.Puts = Math.Max(0, hour.Puts + puts);
        }
    }

    private long HourNow() => _timeProvider.GetUtcNow().ToUnixTimeSeconds() / 3600;

    private ObjectUploadHour CurrentHour()
    {
        var now = HourNow();
        while (_hours.Count > 0 && _hours.Keys.First() < now - WindowHours)
        {
            _hours.Remove(_hours.Keys.First());
        }

        if (!_hours.TryGetValue(now, out var current))
        {
            current = new ObjectUploadHour(now);
            _hours[now] = current;
        }

        while (_hours.Keys.Last() is var last && last > now)
        {
            Merge(_hours[last], current);
            _hours.Remove(last);
        }

        return current;
    }

    private static void Merge(ObjectUploadHour source, ObjectUploadHour target)
    {
        target.Bytes += source.Bytes;
        target.Puts += source.Puts;
        target.CustomerBytes += source.CustomerBytes;
        target.CustomerPuts += source.CustomerPuts;
        target.LocalBytes = Math.Max(target.LocalBytes, source.LocalBytes);
        target.Databases = Math.Max(target.Databases, source.Databases);
    }

    private (long Bytes, long Puts) Used()
    {
        CurrentHour();
        return (_hours.Values.Sum(static hour => hour.Bytes), _hours.Values.Sum(static hour => hour.Puts));
    }

    private (long Bytes, long Puts) Limit()
    {
        CurrentHour();
        var localBytes = Math.Min(_hours.Values.Max(static hour => hour.LocalBytes), CeilingBytes);
        var databases = Math.Min(_hours.Values.Max(static hour => hour.Databases), CeilingPuts);
        return (
            Math.Clamp(localBytes * LocalDataMultiple, FloorBytes, CeilingBytes),
            Math.Min(FloorPuts + (databases * PutsPerDatabase), CeilingPuts));
    }

    private void Measure()
    {
        if (_measuredAt is { } measuredAt && _timeProvider.GetElapsedTime(measuredAt) < MeasureInterval)
        {
            return;
        }

        try
        {
            var size = _measure();
            var hour = CurrentHour();
            hour.LocalBytes = Math.Max(hour.LocalBytes, size.Bytes);
            hour.Databases = Math.Max(hour.Databases, size.Databases);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        _measuredAt = _timeProvider.GetTimestamp();
    }

    private void Settle()
    {
        if (!_exhausted || !Fits())
        {
            return;
        }

        _exhausted = false;
        _blockedBytes = 0;
        _blockedPuts = 0;
        Persist(durable: false);
        _notify(new ObjectUploadsResumed(Describe()));
    }

    private bool Fits()
    {
        var used = Used();
        var limit = Limit();
        return used.Bytes + Math.Min(_blockedBytes, limit.Bytes) <= limit.Bytes
            && used.Puts + Math.Min(_blockedPuts, limit.Puts) <= limit.Puts;
    }

    private DateTimeOffset RetryAt()
    {
        var now = _timeProvider.GetUtcNow();
        if (!_exhausted)
        {
            return now;
        }

        var used = Used();
        var limit = Limit();
        foreach (var hour in _hours.Values)
        {
            used = (used.Bytes - hour.Bytes, used.Puts - hour.Puts);
            if (used.Bytes + _blockedBytes <= limit.Bytes && used.Puts + _blockedPuts <= limit.Puts)
            {
                return DateTimeOffset.FromUnixTimeSeconds((hour.Hour + WindowHours + 1) * 3600);
            }
        }

        return now.AddHours(1);
    }

    private ObjectUploadUsage Describe()
    {
        var used = Used();
        var limit = Limit();
        return new ObjectUploadUsage(
            used.Bytes,
            limit.Bytes,
            used.Puts,
            limit.Puts,
            _exhausted || _unavailable,
            _refusedTotal,
            _hours.Values.Sum(static hour => hour.CustomerBytes),
            _hours.Values.Sum(static hour => hour.CustomerPuts),
            RetryAt());
    }

    private StorageError Refuse(long bytes, long puts)
    {
        _refusedTotal++;
        var used = Used();
        var limit = Limit();
        if (used.Bytes + bytes > limit.Bytes || used.Puts + puts > limit.Puts)
        {
            _blockedBytes = Math.Max(_blockedBytes, bytes);
            _blockedPuts = Math.Max(_blockedPuts, puts);
            if (!_exhausted)
            {
                _exhausted = true;
                _notify(new ObjectUploadsExhausted(Describe()));
            }
        }

        Persist(durable: false);
        return StorageError.UploadBudgetExhausted(string.Create(
            CultureInfo.InvariantCulture,
            $"Background uploads used {used.Bytes} of {limit.Bytes} bytes and {used.Puts} of {limit.Puts} requests in the last {WindowHours} hours."));
    }

    private StorageError RefuseUnrecorded()
    {
        _refusedTotal++;
        return StorageError.UploadBudgetExhausted("The upload ledger cannot be written, so background uploads are held.");
    }

    private bool TryOpen()
    {
        if (_ledger is not null)
        {
            return true;
        }

        if (_disposed)
        {
            return false;
        }

        ObjectUploadLedger? opened = null;
        try
        {
            opened = ObjectUploadLedger.Open(_path);
            var read = opened.Read();
            switch (read)
            {
                case ObjectUploadLedgerState state:
                    Adopt(state);
                    break;
                case ObjectUploadLedgerEmpty:
                    break;
                case ObjectUploadLedgerCorrupt:
                    Add(CurrentHour(), customer: false, CeilingBytes, CeilingPuts);
                    _notify(new ObjectUploadLedgerLost(_path));
                    break;
            }

            _ledger = opened;
            _unavailable = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            opened?.Dispose();
            MarkUnavailable(ex.Message);
            return false;
        }
    }

    private void Adopt(ObjectUploadLedgerState state)
    {
        _sequence = state.Sequence;
        _refusedTotal += state.RefusedTotal;
        _exhausted |= state.Exhausted;
        _blockedBytes = Math.Max(_blockedBytes, state.BlockedBytes);
        _blockedPuts = Math.Max(_blockedPuts, state.BlockedPuts);
        foreach (var hour in state.Hours)
        {
            if (_hours.TryGetValue(hour.Hour, out var current))
            {
                Merge(hour, current);
            }
            else
            {
                _hours[hour.Hour] = hour;
            }
        }

        CurrentHour();
    }

    private bool Persist(bool durable)
    {
        if (_ledger is not { } ledger)
        {
            return false;
        }

        try
        {
            ledger.Write(
                new ObjectUploadLedgerState(++_sequence, _refusedTotal, _exhausted, _blockedBytes, _blockedPuts, [.. _hours.Values]),
                durable);
            _unavailable = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkUnavailable(ex.Message);
            return false;
        }
    }

    private void MarkUnavailable(string detail)
    {
        if (!_unavailable)
        {
            _unavailable = true;
            _notify(new ObjectUploadLedgerUnavailable(_path, detail));
        }
    }
}
