using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record OutboxProject(WebhookRecord[] OpLogHooks, WebhookRecord[] DatabaseCreatedHooks, DateTimeOffset Since, string HookIds);

public sealed partial class WebhookEventBridge
{
    private Dictionary<string, OutboxProject> _projects = new(StringComparer.Ordinal);
    private DateTimeOffset _bridgeStartedAt = DateTimeOffset.MaxValue;

    private async ValueTask<bool> StartOutboxSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var read = await engine.ReadLocalConsumerAsync(SystemStore.SystemDb, OutboxConsumer, cancellationToken);
            var started = read switch
            {
                LocalConsumerPosition position => await ResolveStartedAtAsync(position, cancellationToken),
                DatabaseNotLocal => Failed(SystemNotLocal),
                TerraScale.Engine.StorageFailure failure => Failed(failure.Detail),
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

        _outboxStartedAt = _bridgeStartedAt;
        var found = await engine.FindOriginOpLogStartAsync(SystemStore.SystemDb, engine.NodeId, SeekFrom(DateTimeOffset.MinValue), cancellationToken);
        return found switch
        {
            OpLogStart start => await CreateSystemCursorAsync(position, start.AfterSeq, cancellationToken),
            DatabaseNotLocal => Failed(SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => Failed(failure.Detail),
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
            DatabaseNotLocal => Failed(SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => Failed(failure.Detail),
        };
    }

    private async ValueTask<bool> ResumeOutboxAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _hooksChanged, 0);
        var listed = await store.ListAllWebhookRecordsAsync(cancellationToken);
        var applied = listed switch
        {
            IReadOnlyList<WebhookRecord> hooks => ApplyHooks(hooks),
            WebhookStorageFailure failure => Failed(failure.Message),
        };
        if (!applied)
        {
            return false;
        }

        _dirty.TryAdd(SystemStore.SystemDb, 0);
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
                WebhookStorageFailure failure => Failed(failure.Message),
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
        Volatile.Write(ref _activeProjects, projects.Where(static pair => pair.Value.OpLogHooks.Length > 0).Select(static pair => pair.Key).ToFrozenSet(StringComparer.Ordinal));
        HashSet<string> rewound = [.. projects
            .Where(pair => pair.Value.OpLogHooks.Length > 0
                && !(previous.TryGetValue(pair.Key, out var before) && string.Equals(before.HookIds, pair.Value.HookIds, StringComparison.Ordinal)))
            .Select(static pair => pair.Key)];
        if (rewound.Count > 0)
        {
            foreach (var key in engine.ListDatabaseKeys())
            {
                if (TryParseDatabaseKey(key, out var projectId, out _) && rewound.Contains(projectId))
                {
                    _dirty.TryAdd(key, 0);
                }
            }
        }

        return true;
    }

    private static DateTimeOffset? RewindSince(LocalConsumerMark? mark, OutboxProject project)
    {
        if (mark is null)
        {
            return project.Since;
        }

        if (string.Equals(mark.State, project.HookIds, StringComparison.Ordinal))
        {
            return null;
        }

        HashSet<string> known = [.. mark.State.Split(',', StringSplitOptions.RemoveEmptyEntries)];
        DateTimeOffset? since = null;
        foreach (var hook in project.OpLogHooks)
        {
            if (!known.Contains(hook.Id) && (since is not { } earliest || hook.UpdatedAt < earliest))
            {
                since = hook.UpdatedAt;
            }
        }

        return since;
    }

    private bool Failed(string detail)
    {
        LogStorageFailed(logger, detail);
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
                projects[group.Key] = new OutboxProject(
                    opLog,
                    created,
                    opLog.Length > 0 ? opLog.Min(static hook => hook.CreatedAt) : DateTimeOffset.MaxValue,
                    string.Join(',', opLog.Select(static hook => hook.Id).Order(StringComparer.Ordinal)));
            }
        }

        return projects;
    }
}
