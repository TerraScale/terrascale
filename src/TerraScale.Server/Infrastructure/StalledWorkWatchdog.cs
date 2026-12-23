using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

public sealed partial class StalledWorkWatchdog(TimeProvider timeProvider, ILogger<StalledWorkWatchdog> logger) : BackgroundService
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(5);

    private const int AlertsPerMinute = 5;
    private const double ClockTicksPerSecond = 100;
    private const double BusyShare = 0.75;
    private const string TaskDirectory = "/proc/self/task";

    private readonly ConcurrentDictionary<long, TrackedRequest> _inFlight = new();
    private readonly Dictionary<int, ThreadSample> _threads = [];
    private long _nextTicket;
    private long _lastScan;
    private long _alertWindowStart;
    private int _alertsInWindow;
    private int _suppressedAlerts;

    public static void NoteForwarded(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<TrackedRequest>() is { } tracked)
        {
            tracked.Forwarded = true;
        }
    }

    internal long Enter(HttpContext context)
    {
        var ticket = Interlocked.Increment(ref _nextTicket);
        var tracked = new TrackedRequest(context, context.TraceIdentifier, context.Request.Method, timeProvider.GetTimestamp());
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            context.Request.Body = new BodyWatch(context.Request.Body, context.Request.ContentLength, tracked);
        }
        else
        {
            tracked.BodyDone = true;
        }

        context.Features.Set(tracked);
        context.Response.OnStarting(static state =>
        {
            ((TrackedRequest)state).ResponseStarted = true;
            return Task.CompletedTask;
        }, tracked);
        _inFlight[ticket] = tracked;
        return ticket;
    }

    internal void Exit(long ticket) => _inFlight.TryRemove(ticket, out _);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _lastScan = timeProvider.GetTimestamp();
        _alertWindowStart = _lastScan;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ScanInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var now = timeProvider.GetTimestamp();
            try
            {
                ScanRequests(now);
                ScanThreads(now);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogScanFailed(logger, ex.GetType().Name);
            }

            _lastScan = now;
        }
    }

    private void ScanRequests(long now)
    {
        if (timeProvider.GetElapsedTime(_alertWindowStart, now) >= TimeSpan.FromMinutes(1))
        {
            if (_suppressedAlerts > 0)
            {
                LogSuppressedAlerts(logger, _suppressedAlerts, Limit.TotalSeconds);
            }

            _alertWindowStart = now;
            _alertsInWindow = 0;
            _suppressedAlerts = 0;
        }

        foreach (var (ticket, tracked) in _inFlight)
        {
            if (tracked.Reported || tracked.ResponseStarted)
            {
                continue;
            }

            var elapsed = timeProvider.GetElapsedTime(tracked.Started, now);
            if (elapsed < Limit || EndpointName(ticket, tracked) is not { } endpoint)
            {
                continue;
            }

            tracked.Reported = true;
            var seconds = Math.Round(elapsed.TotalSeconds);
            if (!tracked.BodyDone)
            {
                LogWaitingRequest(logger, tracked.RequestId, tracked.Method, endpoint, seconds, "its body is still arriving");
            }
            else if (tracked.Forwarded)
            {
                LogWaitingRequest(logger, tracked.RequestId, tracked.Method, endpoint, seconds, "another server handles it");
            }
            else if (_alertsInWindow >= AlertsPerMinute)
            {
                _suppressedAlerts++;
            }
            else
            {
                _alertsInWindow++;
                LogStalledRequest(logger, tracked.RequestId, tracked.Method, endpoint, seconds);
            }
        }
    }

    private string? EndpointName(long ticket, TrackedRequest tracked)
    {
        try
        {
            var name = tracked.Context.GetEndpoint()?.DisplayName ?? "no endpoint";
            return _inFlight.ContainsKey(ticket) && !tracked.ResponseStarted ? name : null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private void ScanThreads(long now)
    {
        if (!Directory.Exists(TaskDirectory))
        {
            return;
        }

        var wall = timeProvider.GetElapsedTime(_lastScan, now).TotalSeconds;
        var seen = new HashSet<int>();
        foreach (var directory in Directory.EnumerateDirectories(TaskDirectory))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var tid)
                || CpuTicks(ReadTaskFile(directory, "stat")) is not { } ticks)
            {
                continue;
            }

            seen.Add(tid);
            if (!_threads.TryGetValue(tid, out var sample))
            {
                _threads[tid] = new ThreadSample(ticks, BusySince: null, Reported: false);
                continue;
            }

            var busy = wall > 0 && (ticks - sample.Ticks) / ClockTicksPerSecond >= wall * BusyShare;
            var since = busy ? sample.BusySince ?? _lastScan : (long?)null;
            var reported = busy && sample.Reported;
            if (since is { } start && !reported && timeProvider.GetElapsedTime(start, now) >= Limit)
            {
                reported = true;
                LogBusyThread(logger, tid, ReadTaskFile(directory, "comm")?.Trim() ?? "unknown", Math.Round(timeProvider.GetElapsedTime(start, now).TotalSeconds));
            }

            _threads[tid] = new ThreadSample(ticks, since, reported);
        }

        foreach (var gone in _threads.Keys.Where(tid => !seen.Contains(tid)).ToArray())
        {
            _threads.Remove(gone);
        }
    }

    private static long? CpuTicks(string? stat)
    {
        if (stat is null)
        {
            return null;
        }

        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return fields.Length > 12
            && long.TryParse(fields[11], NumberStyles.None, CultureInfo.InvariantCulture, out var user)
            && long.TryParse(fields[12], NumberStyles.None, CultureInfo.InvariantCulture, out var system)
                ? user + system
                : null;
    }

    private static string? ReadTaskFile(string directory, string name)
    {
        try
        {
            return File.ReadAllText(Path.Join(directory, name));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 9020, Level = LogLevel.Error, Message = "Request {RequestId} ({Method} {Endpoint}) has run {Seconds} s without sending a response byte")]
    private static partial void LogStalledRequest(ILogger logger, string requestId, string method, string endpoint, double seconds);

    [LoggerMessage(EventId = 9021, Level = LogLevel.Warning, Message = "Request {RequestId} ({Method} {Endpoint}) has run {Seconds} s without sending a response byte while {Reason}")]
    private static partial void LogWaitingRequest(ILogger logger, string requestId, string method, string endpoint, double seconds, string reason);

    [LoggerMessage(EventId = 9022, Level = LogLevel.Error, Message = "Thread {ThreadId} ({ThreadName}) has been busy without pause for {Seconds} s")]
    private static partial void LogBusyThread(ILogger logger, int threadId, string threadName, double seconds);

    [LoggerMessage(EventId = 9024, Level = LogLevel.Warning, Message = "{Count} more requests ran {Seconds} s without sending a response byte in the last minute")]
    private static partial void LogSuppressedAlerts(ILogger logger, int count, double seconds);

    [LoggerMessage(EventId = 9023, Level = LogLevel.Warning, Message = "The stalled work scan failed with {Error} and runs again in the next interval")]
    private static partial void LogScanFailed(ILogger logger, string error);

    private readonly record struct ThreadSample(long Ticks, long? BusySince, bool Reported);
}
