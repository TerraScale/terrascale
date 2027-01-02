using System.Collections.Frozen;
using System.Globalization;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record OutboxProject(WebhookRecord[] OpLogHooks, WebhookRecord[] DatabaseCreatedHooks, string State);

public sealed partial class WebhookEventBridge
{
    private static readonly string[] DatabaseCreatedEvents = [WebhookEventTypes.DatabaseCreated];

    private Dictionary<string, OutboxProject> _projects = new(StringComparer.Ordinal);
    private WebhookRecord[] _databaseCreatedHooks = [];
    private string? _systemState;
    private DateTimeOffset _bridgeStartedAt = DateTimeOffset.MaxValue;
    private DateTimeOffset _databaseCreatedFloor = DateTimeOffset.MinValue;

    private async ValueTask<bool> StartOutboxSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var read = await engine.ReadLocalConsumerAsync(SystemStore.SystemDb, OutboxConsumer, cancellationToken);
            var started = read switch
            {
                LocalConsumerPosition position => await ResolveStartedAtAsync(position, cancellationToken),
                DatabaseNotLocal => Failed("start_outbox", SystemStore.SystemDb, SystemNotLocal),
                TerraScale.Engine.StorageFailure failure => Failed("start_outbox", SystemStore.SystemDb, failure.Detail, failure.Kind is StorageContended),
            };
            return started && await ResumeOutboxAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
            return false;
        }
    }

    private async ValueTask<bool> ResolveStartedAtAsync(LocalConsumerPosition position, CancellationToken cancellationToken)
    {
        if (position.Mark is { } mark)
        {
            _outboxStartedAt = mark.StartedAt;
            return true;
        }

        _outboxStartedAt = _bridgeStartedAt - UpgradeOverlap;
        _databaseCreatedFloor = _bridgeStartedAt;
        var found = await engine.FindOriginOpLogStartAsync(SystemStore.SystemDb, engine.NodeId, SeekFrom(DateTimeOffset.MinValue), cancellationToken);
        return found switch
        {
            OpLogStart start => await CreateSystemCursorAsync(position, start.AfterSeq, cancellationToken),
            DatabaseNotLocal => Failed("resolve_start", SystemStore.SystemDb, SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => Failed("resolve_start", SystemStore.SystemDb, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<bool> CreateSystemCursorAsync(LocalConsumerPosition position, long afterSeq, CancellationToken cancellationToken)
    {
        var created = await engine.AdvanceLocalConsumerAsync(
            new LocalConsumerAdvance(SystemStore.SystemDb, OutboxConsumer, null, position.RestoreEpoch, afterSeq, null, string.Empty, _outboxStartedAt),
            cancellationToken);
        return created switch
        {
            LocalConsumerAdvanced => true,
            LocalConsumerMoved => false,
            DatabaseNotLocal => Failed("create_system_cursor", SystemStore.SystemDb, SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => Failed("create_system_cursor", SystemStore.SystemDb, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<bool> ResumeOutboxAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _hooksChanged, 0);
        var listed = await store.ListAllWebhookRecordsAsync(cancellationToken);
        var applied = listed switch
        {
            IReadOnlyList<WebhookRecord> hooks => ApplyHooks(hooks),
            WebhookStorageFailure failure => Failed("resume_hooks", SystemStore.SystemDb, failure.Message),
        };
        if (!applied)
        {
            return false;
        }

        Enqueue(SystemStore.SystemDb);
        _pins.HoldAll(false);
        LogOutboxStarted(logger, _outboxStartedAt, _dirty.Count);
        return true;
    }

    private async ValueTask ReloadHooksSafelyAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _hooksChanged, 0);
        bool reloaded;
        try
        {
            var listed = await store.ListAllWebhookRecordsAsync(cancellationToken);
            reloaded = listed switch
            {
                IReadOnlyList<WebhookRecord> hooks => ApplyHooks(hooks),
                WebhookStorageFailure failure => Failed("reload_hooks", SystemStore.SystemDb, failure.Message),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
            reloaded = false;
        }

        if (!reloaded)
        {
            _hooksRetryAt = time.GetUtcNow() + OutboxRetryDelay;
            Volatile.Write(ref _hooksChanged, 1);
        }
    }

    private bool ApplyHooks(IReadOnlyList<WebhookRecord> hooks)
    {
        var previous = _projects;
        var projects = BuildProjects(hooks);
        _projects = projects;
        _databaseCreatedHooks = [.. projects.Values.SelectMany(static project => project.DatabaseCreatedHooks)];
        var systemState = ListeningState(_databaseCreatedHooks, DatabaseCreatedEvents);
        if (!string.Equals(systemState, _systemState, StringComparison.Ordinal))
        {
            _systemState = systemState;
            Enqueue(SystemStore.SystemDb);
        }

        Volatile.Write(ref _activeProjects, projects.Where(static pair => pair.Value.OpLogHooks.Length > 0).Select(static pair => pair.Key).ToFrozenSet(StringComparer.Ordinal));
        HashSet<string> changed = [.. projects
            .Where(pair => pair.Value.OpLogHooks.Length > 0
                && !(previous.TryGetValue(pair.Key, out var before) && string.Equals(before.State, pair.Value.State, StringComparison.Ordinal)))
            .Select(static pair => pair.Key)
            .Concat(previous
                .Where(pair => pair.Value.OpLogHooks.Length > 0
                    && !(projects.TryGetValue(pair.Key, out var after) && after.OpLogHooks.Length > 0))
                .Select(static pair => pair.Key))];
        if (changed.Count > 0)
        {
            foreach (var key in KnownDatabaseKeys())
            {
                if (TryParseDatabaseKey(key, out var projectId, out _) && changed.Contains(projectId))
                {
                    Enqueue(key);
                }
            }
        }

        return true;
    }

    private IEnumerable<string> KnownDatabaseKeys()
    {
        if (Interlocked.CompareExchange(ref _knownDatabasesSeeded, 1, 0) == 0)
        {
            foreach (var key in engine.ListDatabaseKeys())
            {
                if (!string.Equals(key, SystemStore.SystemDb, StringComparison.Ordinal))
                {
                    _knownDatabases.TryAdd(key, 0);
                }
            }
        }

        return _knownDatabases.Keys;
    }

    private static long? RewindSince(LocalConsumerMark? mark, IReadOnlyList<WebhookRecord> hooks, string state, IReadOnlyList<string> eventTypes)
    {
        if (mark is not null && string.Equals(mark.State, state, StringComparison.Ordinal))
        {
            return null;
        }

        var scanned = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var part in (mark?.State ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseScanned(part) is var (hookId, hlc))
            {
                scanned[hookId] = hlc;
            }
        }

        long? since = null;
        foreach (var hook in hooks)
        {
            var known = scanned.TryGetValue(hook.Id, out var hlc) ? hlc : long.MinValue;
            foreach (var type in eventTypes)
            {
                if (hook.Subscribes(type)
                    && hook.ListeningSince(type) is var listening
                    && listening > known
                    && (since is not { } earliest || listening < earliest))
                {
                    since = listening;
                }
            }
        }

        return since;
    }

    private static (string HookId, long Hlc)? ParseScanned(string part)
    {
        var hash = part.LastIndexOf('#');
        if (hash > 0 && long.TryParse(part.AsSpan(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
        {
            return (part[..hash], hlc);
        }

        var at = part.LastIndexOf('@');
        return at > 0 && long.TryParse(part.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            ? (part[..at], WebhookListening.FromTime(new DateTimeOffset(Math.Max(ticks, DateTimeOffset.UnixEpoch.UtcTicks), TimeSpan.Zero)))
            : null;
    }

    private static string ListeningState(IEnumerable<WebhookRecord> hooks, IReadOnlyList<string> eventTypes) =>
        string.Join(',', hooks
            .Select(hook => (hook.Id, Hlc: eventTypes.Where(hook.Subscribes).Max(hook.ListeningSince)))
            .OrderBy(static entry => entry.Id, StringComparer.Ordinal)
            .Select(static entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Id}#{entry.Hlc}")));

    private bool Failed(string operation, string databaseKey, string detail, bool contended = false)
    {
        ReportStorageFailure(operation, databaseKey, detail, contended);
        return false;
    }

    private static Dictionary<string, OutboxProject> BuildProjects(IReadOnlyList<WebhookRecord> hooks)
    {
        var projects = new Dictionary<string, OutboxProject>(StringComparer.Ordinal);
        foreach (var group in hooks.GroupBy(static hook => hook.ProjectId, StringComparer.Ordinal))
        {
            WebhookRecord[] opLog = [.. group.Where(static hook => SubscribesToAny(hook, ProjectOpLogEvents))];
            WebhookRecord[] created = [.. group.Where(static hook => hook.Subscribes(WebhookEventTypes.DatabaseCreated))];
            if (opLog.Length > 0 || created.Length > 0)
            {
                projects[group.Key] = new OutboxProject(opLog, created, ListeningState(opLog, ProjectOpLogEvents));
            }
        }

        return projects;
    }
}
