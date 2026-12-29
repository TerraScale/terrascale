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

    private const int LeastClosed = 4;
    private const int MostClosed = 32;
    private const long Megabyte = 1024 * 1024;
    private const long AssumedServerBytes = 128 * Megabyte;

    private static readonly TimeSpan CalmPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BusyPause = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UnusedFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestWaitWhileRefusing = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BetweenCompactions = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LongestOpeningDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OpeningPoll = TimeSpan.FromMilliseconds(100);

    private static readonly string[] SettlesQueueMessage = ["/ack", "/ack/batch", "/extend", "/retry"];
    private static readonly AsyncLocal<bool> Settling = new();

    private readonly SemaphoreSlim _oneOpening = new(1);
    private bool _short;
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
        if (!Volatile.Read(ref _refusing))
        {
            return false;
        }

        var settles = SettlesMessage(request);
        Settling.Value = settles;
        if (settles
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

    public ValueTask<IDisposable?> EnterAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _short) && !Settling.Value ? DelayAsync(cancellationToken) : ValueTask.FromResult<IDisposable?>(null);

    public override void Dispose()
    {
        engine.UseOpeningGate(null);
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ProcessMemory.Read().AnonymousBytes is null)
        {
            return;
        }

        engine.UseOpeningGate(this);
        LogStarted(logger, marks.LimitBytes / Megabyte, marks.CloseBytes / Megabyte, marks.RefuseBytes / Megabyte);
        try
        {
            while (true)
            {
                var used = Used();
                Check(used);
                await Task.Delay(used > marks.CloseBytes / 10 * 8 ? BusyPause : CalmPause, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            engine.UseOpeningGate(null);
        }
    }

    private static long Used() => ProcessMemory.Read().AnonymousBytes ?? 0;

    private async ValueTask<IDisposable?> DelayAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _delayed);
        await _oneOpening.WaitAsync(cancellationToken);
        try
        {
            var started = timeProvider.GetTimestamp();
            while (Volatile.Read(ref _short) && timeProvider.GetElapsedTime(started) < LongestOpeningDelay)
            {
                await Task.Delay(OpeningPoll, timeProvider, cancellationToken);
            }

            return new Opening(_oneOpening);
        }
        catch
        {
            _oneOpening.Release();
            throw;
        }
    }

    private void Check(long used)
    {
        if (used < marks.RefuseBytes)
        {
            Volatile.Write(ref _short, false);
            if (Volatile.Read(ref _refusing))
            {
                Volatile.Write(ref _refusing, false);
                LogAccepting(logger, used / Megabyte);
            }
        }

        if (used < marks.CloseBytes)
        {
            _wait = FirstWait;
            _lastRound = 0;
            return;
        }

        if (used >= marks.RefuseBytes)
        {
            Volatile.Write(ref _short, true);
        }

        if (_lastRound != 0
            && timeProvider.GetElapsedTime(_lastRound) < _wait
            && used < _afterLastRound + marks.LimitBytes / 20)
        {
            return;
        }

        Round(used);
    }

    private void Round(long used)
    {
        var open = Math.Max(1, engine.OpenDatabases);
        var each = Math.Max(1, (used - AssumedServerBytes) / open);
        var wanted = (int)Math.Clamp((used - (marks.CloseBytes / 10 * 9)) / each, LeastClosed, MostClosed);
        var watched = changes.WatchedDatabases();
        var closed = engine.CloseLeastUsed(wanted, UnusedFor, key => live.IsWatched(key) || watched.Contains(key));
        DocumentEngine.ReturnFreeMemory();
        Interlocked.Add(ref _closed, closed);
        Interlocked.Increment(ref _rounds);
        var after = Used();
        if (after >= marks.RefuseBytes && MayCompact())
        {
            _lastCompaction = timeProvider.GetTimestamp();
            Interlocked.Increment(ref _compactions);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            after = Used();
        }

        var refuse = after >= marks.RefuseBytes;
        if (refuse && !Volatile.Read(ref _refusing))
        {
            LogRefusing(logger, after / Megabyte, engine.OpenDatabases);
        }

        Volatile.Write(ref _short, refuse);
        Volatile.Write(ref _refusing, refuse);
        _wait = after < marks.CloseBytes ? FirstWait : TimeSpan.FromTicks(Math.Min(_wait.Ticks * 2, (refuse ? LongestWaitWhileRefusing : LongestWait).Ticks));
        _afterLastRound = after;
        _lastRound = timeProvider.GetTimestamp();
        LogRound(logger, closed, used / Megabyte, after / Megabyte, marks.CloseBytes / Megabyte, engine.OpenDatabases);
    }

    private bool MayCompact() => _lastCompaction == 0 || timeProvider.GetElapsedTime(_lastCompaction) >= BetweenCompactions;

    private sealed class Opening(SemaphoreSlim turn) : IDisposable
    {
        public void Dispose() => turn.Release();
    }

    [LoggerMessage(EventId = 8190, Level = LogLevel.Information, Message = "Database memory guard: limit {LimitMb} MiB, closes databases above {CloseMb} MiB and refuses to open more above {RefuseMb} MiB of private memory")]
    private static partial void LogStarted(ILogger logger, long limitMb, long closeMb, long refuseMb);

    [LoggerMessage(EventId = 8191, Level = LogLevel.Information, Message = "Closed {Closed} least recently used databases: private memory {BeforeMb} to {AfterMb} MiB, mark {MarkMb} MiB, {Open} still open")]
    private static partial void LogRound(ILogger logger, int closed, long beforeMb, long afterMb, long markMb, int open);

    [LoggerMessage(EventId = 8192, Level = LogLevel.Warning, Message = "Memory is short at {UsedMb} MiB with {Open} databases open: requests for closed databases are refused until it falls")]
    private static partial void LogRefusing(ILogger logger, long usedMb, int open);

    [LoggerMessage(EventId = 8193, Level = LogLevel.Information, Message = "Memory fell to {UsedMb} MiB: closed databases are opened again")]
    private static partial void LogAccepting(ILogger logger, long usedMb);
}
