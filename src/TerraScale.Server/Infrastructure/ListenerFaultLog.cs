using System.Reflection;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

internal sealed partial class ListenerFaultLog(TimeProvider time, ILogger<ListenerFaultLog> logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<(MethodInfo Listener, Type Fault), Seen> _seen = [];

    internal void Report(ListenerFault fault)
    {
        var listener = fault.Listener.Method;
        var key = (listener, fault.Exception.GetType());
        var now = time.GetUtcNow();
        long unlogged;
        lock (_gate)
        {
            if (_seen.TryGetValue(key, out var seen) && now - seen.LoggedAt < Interval)
            {
                _seen[key] = seen with { Unlogged = seen.Unlogged + 1 };
                return;
            }

            unlogged = seen.Unlogged;
            _seen[key] = new Seen(now, 0);
        }

        LogFault(logger, $"{listener.DeclaringType?.FullName}.{listener.Name}", fault.DatabaseKey, unlogged, fault.Exception);
    }

    private readonly record struct Seen(DateTimeOffset LoggedAt, long Unlogged);

    [LoggerMessage(EventId = 7010, Level = LogLevel.Error, Message = "Listener {Listener} failed on a change of database {DatabaseKey}, so what it keeps may be out of date. The change itself is stored. {Unlogged} equal faults since the last line were not logged")]
    private static partial void LogFault(ILogger logger, string listener, string databaseKey, long unlogged, Exception exception);
}
