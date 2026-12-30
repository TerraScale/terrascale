using TerraScale.Engine;
using TerraScale.Server.Features.Health;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Memory;

public sealed record DatabaseMemoryStatus(
    long LimitBytes,
    long CloseAtBytes,
    long RefuseAtBytes,
    bool Refusing,
    long Closed,
    long Rounds,
    long Compactions,
    long Refused,
    long DelayedOpenings);

public sealed partial class DatabaseMemoryGuard(
    DocumentEngine engine,
    MemoryMarks marks,
    LiveRegistry live,
    ChangeStreamHub changes,
    TimeProvider timeProvider,
    ILogger<DatabaseMemoryGuard> logger) : BackgroundService, IDatabaseOpeningGate
{
    public const string RefusedCode = "server_memory_low";

    private const string RetryAfterSeconds = "2";
    private const string RefusedMessage = "This server is short of memory and does not open another database right now; nothing was read or written. Retry after the Retry-After delay.";
    private const string PlatformKeyPrefix = "p_" + PlatformIdentity.ProjectId + "_";

    private const int ClosedAtOnce = 4;
    private const int MostClosed = 32;
    private const int MostWaiting = 8;
    private const long Megabyte = 1024 * 1024;

    private static readonly TimeSpan CalmSampling = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan BusySampling = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan UnusedFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestWaitWhileRefusing = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BetweenCompactions = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OpeningCounts = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestHold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OpeningPoll = TimeSpan.FromMilliseconds(100);

    private static readonly string[] SettlesQueueMessage = ["/ack", "/ack/batch", "/extend", "/retry", "/release"];
    private static readonly AsyncLocal<bool> Settling = new();

    private readonly SemaphoreSlim _oneOpening = new(1);
    private readonly SemaphoreSlim _oneSettling = new(1);
    private readonly Lock _openingsLock = new();
    private readonly List<Opening> _openings = [];
    private long _used;
    private int _waiting;
    private bool _refusing;
    private long _closed;
    private long _rounds;
    private long _compactions;
    private long _refused;
    private long _delayed;
    private TimeSpan _wait = FirstWait;
    private long _lastRound;
    private long _afterLastRound;
    private long _lastCompaction;

    public bool IsUnderChannelPressure =>
        Volatile.Read(ref _refusing) || Interlocked.Read(ref _used) >= marks.CloseBytes / 100 * 85;

    public DatabaseMemoryStatus Status() =>
        new(
            marks.LimitBytes,
            marks.CloseBytes,
            marks.RefuseBytes,
            Volatile.Read(ref _refusing),
            Interlocked.Read(ref _closed),
            Interlocked.Read(ref _rounds),
            Interlocked.Read(ref _compactions),
            Interlocked.Read(ref _refused),
            Interlocked.Read(ref _delayed));

    public bool Refuses(string databaseKey, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var used = Interlocked.Read(ref _used);
        var crowded = Volatile.Read(ref _waiting) >= MostWaiting;
        var full = Volatile.Read(ref _refusing) || (crowded && used >= marks.CloseBytes / 10 * 8);
        if (!full && !crowded && used < marks.CloseBytes)
        {
            return false;
        }

        var settles = SettlesMessage(request);
        Settling.Value = settles;
        if (settles
            || !full
            || IsPlatform(databaseKey)
            || engine.IsOpen(databaseKey)
            || (HttpMethods.IsGet(request.Method) && !engine.DatabaseExists(databaseKey)))
        {
            return false;
        }

        Interlocked.Increment(ref _refused);
        return true;
    }

    private static bool SettlesMessage(HttpRequest request)
    {
        if (request.Path.Value is not { } path || !path.Contains("/queues/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var end = path.AsSpan().TrimEnd('/');
        foreach (var suffix in SettlesQueueMessage)
        {
            if (end.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static Task RefuseAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ReadCacheHeaders.ApplyNoStore(context.Response);
        context.Response.Headers.RetryAfter = RetryAfterSeconds;
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, RefusedCode, RefusedMessage).ExecuteAsync(context);
    }

    private static bool IsPlatform(string databaseKey) =>
        DocumentEngine.IsPlatformDatabaseKey(databaseKey) || databaseKey.StartsWith(PlatformKeyPrefix, StringComparison.Ordinal);

    public ValueTask<IDatabaseOpening> EnterAsync(long likelyBytes, CancellationToken cancellationToken) =>
        EnterBelowMark(likelyBytes) is { } opening ? ValueTask.FromResult<IDatabaseOpening>(opening) : TakeTurnAsync(likelyBytes, cancellationToken);

    public override void Dispose()
    {
        engine.UseOpeningGate(null);
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ProcessMemory.Read().AnonymousBytes is null)
        {
            return Task.CompletedTask;
        }

        engine.UseOpeningGate(this);
        LogStarted(logger, marks.LimitBytes / Megabyte, marks.CloseBytes / Megabyte, marks.RefuseBytes / Megabyte);
        return Task.WhenAll(
            Task.Factory.StartNew(() => Watch(stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
            Task.Factory.StartNew(() => Close(stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }

    private void Watch(CancellationToken stoppingToken)
    {
        while (!stoppingToken.WaitHandle.WaitOne(Interlocked.Read(ref _used) > marks.CloseBytes / 10 * 8 ? BusySampling : CalmSampling))
        {
            Sample();
        }

        engine.UseOpeningGate(null);
    }

    private void Close(CancellationToken stoppingToken)
    {
        while (!stoppingToken.WaitHandle.WaitOne(CalmSampling))
        {
            var used = Interlocked.Read(ref _used);
            if (used < marks.CloseBytes)
            {
                _wait = FirstWait;
                _lastRound = 0;
            }
            else if (_lastRound == 0
                || timeProvider.GetElapsedTime(_lastRound) >= _wait
                || used >= _afterLastRound + marks.LimitBytes / 20)
            {
                Round(used, stoppingToken);
            }
        }
    }

    private long Sample()
    {
        var used = ProcessMemory.Read().AnonymousBytes ?? 0;
        Interlocked.Exchange(ref _used, used);
        var refuse = used >= marks.RefuseBytes;
        if (Interlocked.Exchange(ref _refusing, refuse) != refuse)
        {
            LogTurn(refuse, used);
        }

        return used;
    }

    private void LogTurn(bool refuse, long used)
    {
        if (refuse)
        {
            LogRefusing(logger, used / Megabyte, engine.OpenDatabases);
        }
        else
        {
            LogAccepting(logger, used / Megabyte);
        }
    }

    private long Expected()
    {
        lock (_openingsLock)
        {
            var expected = Sample();
            for (var i = _openings.Count - 1; i >= 0; i--)
            {
                var opening = _openings[i];
                if (opening.Ended && timeProvider.GetElapsedTime(opening.Started) > OpeningCounts)
                {
                    _openings.RemoveAt(i);
                }
                else
                {
                    expected += opening.Bytes;
                }
            }

            return expected;
        }
    }

    private Opening? EnterBelowMark(long likelyBytes)
    {
        lock (_openingsLock)
        {
            return Expected() + likelyBytes < marks.CloseBytes ? CountOpening(likelyBytes, turn: null) : null;
        }
    }

    private Opening CountOpening(long bytes, SemaphoreSlim? turn)
    {
        var opening = new Opening(bytes, timeProvider.GetTimestamp(), turn);
        lock (_openingsLock)
        {
            _openings.Add(opening);
        }

        return opening;
    }

    private async ValueTask<IDatabaseOpening> TakeTurnAsync(long likelyBytes, CancellationToken cancellationToken)
    {
        var settles = Settling.Value;
        var turn = settles ? _oneSettling : _oneOpening;
        Interlocked.Increment(ref _delayed);
        Interlocked.Increment(ref _waiting);
        try
        {
            await turn.WaitAsync(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        try
        {
            var started = timeProvider.GetTimestamp();
            for (var expected = Expected(); expected >= (settles ? marks.HoldBytes : marks.RefuseBytes); expected = Expected())
            {
                if (timeProvider.GetElapsedTime(started) >= (expected >= marks.HoldBytes && !settles ? LongestHold : LongestDelay))
                {
                    break;
                }

                await Task.Delay(OpeningPoll, timeProvider, cancellationToken);
            }

            return CountOpening(likelyBytes, turn);
        }
        catch
        {
            turn.Release();
            throw;
        }
    }

    private void Round(long used, CancellationToken stoppingToken)
    {
        var started = timeProvider.GetTimestamp();
        var watched = changes.WatchedDatabases();
        var closed = 0;
        var after = used;
        while (closed < MostClosed && after >= marks.CloseBytes / 10 * 9 && !stoppingToken.IsCancellationRequested)
        {
            var now = engine.CloseLeastUsed(ClosedAtOnce, UnusedFor, key => live.IsWatched(key) || watched.Contains(key));
            DocumentEngine.ReturnFreeMemory();
            after = Sample();
            closed += now;
            if (now == 0)
            {
                break;
            }
        }

        Interlocked.Add(ref _closed, closed);
        Interlocked.Increment(ref _rounds);
        if (after >= marks.RefuseBytes && MayCompact())
        {
            _lastCompaction = timeProvider.GetTimestamp();
            Interlocked.Increment(ref _compactions);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            after = Sample();
        }

        _wait = after < marks.CloseBytes
            ? FirstWait
            : TimeSpan.FromTicks(Math.Min(_wait.Ticks * 2, (after >= marks.RefuseBytes ? LongestWaitWhileRefusing : LongestWait).Ticks));
        _afterLastRound = after;
        _lastRound = timeProvider.GetTimestamp();
        var elapsedMs = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
        LogRound(logger, closed, used / Megabyte, after / Megabyte, marks.CloseBytes / Megabyte, engine.OpenDatabases, elapsedMs);
    }

    private bool MayCompact() => _lastCompaction == 0 || timeProvider.GetElapsedTime(_lastCompaction) >= BetweenCompactions;

    private sealed class Opening(long bytes, long started, SemaphoreSlim? turn) : IDatabaseOpening
    {
        private long _bytes = bytes;
        private bool _ended;

        public long Started => started;

        public long Bytes => Interlocked.Read(ref _bytes);

        public bool Ended => Volatile.Read(ref _ended);

        public void Needs(long bytes) => Interlocked.Exchange(ref _bytes, bytes);

        public void Dispose()
        {
            Volatile.Write(ref _ended, true);
            turn?.Release();
        }
    }

    [LoggerMessage(EventId = 8190, Level = LogLevel.Information, Message = "Database memory guard: limit {LimitMb} MiB, closes databases above {CloseMb} MiB and refuses to open more above {RefuseMb} MiB of private memory")]
    private static partial void LogStarted(ILogger logger, long limitMb, long closeMb, long refuseMb);

    [LoggerMessage(EventId = 8191, Level = LogLevel.Information, Message = "Closed {Closed} least recently used databases: private memory {BeforeMb} to {AfterMb} MiB, mark {MarkMb} MiB, {Open} still open, {ElapsedMs} ms")]
    private static partial void LogRound(ILogger logger, int closed, long beforeMb, long afterMb, long markMb, int open, long elapsedMs);

    [LoggerMessage(EventId = 8192, Level = LogLevel.Warning, Message = "Memory is short at {UsedMb} MiB with {Open} databases open: requests for closed databases are refused until it falls")]
    private static partial void LogRefusing(ILogger logger, long usedMb, int open);

    [LoggerMessage(EventId = 8193, Level = LogLevel.Information, Message = "Memory fell to {UsedMb} MiB: closed databases are opened again")]
    private static partial void LogAccepting(ILogger logger, long usedMb);
}
