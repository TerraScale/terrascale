using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record OutboxProject(WebhookRecord[] OpLogHooks, WebhookRecord[] DatabaseCreatedHooks, DateTimeOffset Since);

public sealed partial class WebhookEventBridge
{
    public static readonly TimeSpan RebootTolerance = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, string> _knownHooks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WebhookCursor?> _unsavedCursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _unsavedHooks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _unsavedMeta = new(StringComparer.Ordinal);
    private Dictionary<string, OutboxProject> _projects = new(StringComparer.Ordinal);
    private DateTimeOffset _bridgeStartedAt = DateTimeOffset.MaxValue;

    private async ValueTask<bool> StartOutboxSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var loaded = await _outboxCursors.LoadAsync(cancellationToken);
            return loaded switch
            {
                WebhookOutboxState state => await ResumeOutboxAsync(state, cancellationToken),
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
            return false;
        }
    }

    private async ValueTask<bool> ResumeOutboxAsync(WebhookOutboxState state, CancellationToken cancellationToken)
    {
        var bootedAt = time.GetUtcNow() - time.GetElapsedTime(0);
        var powerLost = !state.StoppedCleanly && state.BootedAt is { } previous && (previous - bootedAt).Duration() > RebootTolerance;
        _cursors.Clear();
        _knownHooks.Clear();
        _unsavedCursors.Clear();
        _unsavedHooks.Clear();
        _unsavedMeta.Clear();
        foreach (var (key, cursor) in state.Cursors)
        {
            if (powerLost)
            {
                _unsavedCursors[key] = null;
            }
            else
            {
                _cursors[key] = cursor;
            }
        }

        foreach (var (hookId, projectId) in state.KnownHooks)
        {
            _knownHooks[hookId] = projectId;
        }

        _outboxStartedAt = state.StartedAt ?? _bridgeStartedAt;
        _unsavedMeta[WebhookOutboxCursors.StartedAtKey] = WebhookOutboxCursors.FormatMeta(_outboxStartedAt);
        _unsavedMeta[WebhookOutboxCursors.BootedAtKey] = WebhookOutboxCursors.FormatMeta(bootedAt);
        _unsavedMeta[WebhookOutboxCursors.CleanStopKey] = "0";
        Volatile.Write(ref _hooksChanged, 0);
        var listed = await store.ListAllWebhookRecordsAsync(cancellationToken);
        var applied = listed switch
        {
            IReadOnlyList<WebhookRecord> hooks => await ApplyHooksAsync(hooks, cancellationToken),
            WebhookStorageFailure failure => Failed(failure.Message),
        };
        if (!applied)
        {
            _outboxStartedAt = DateTimeOffset.MaxValue;
            return false;
        }

        List<string> keys = [SystemStore.SystemDb, .. engine.ListDatabaseKeys().Where(key => TryParseDatabaseKey(key, out var projectId, out _) && IsActive(projectId))];
        if (!await SaveOutboxAsync(false, cancellationToken))
        {
            _outboxStartedAt = DateTimeOffset.MaxValue;
            return false;
        }

        foreach (var key in keys)
        {
            _dirty.TryAdd(key, 0);
        }

        LogOutboxStarted(logger, _outboxStartedAt, _cursors.Count, keys.Count, powerLost ? state.Cursors.Count : 0);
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
                IReadOnlyList<WebhookRecord> hooks => await ApplyHooksAsync(hooks, cancellationToken),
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

    private async ValueTask<bool> ApplyHooksAsync(IReadOnlyList<WebhookRecord> hooks, CancellationToken cancellationToken)
    {
        var projects = BuildProjects(hooks);
        var rewinds = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (projectId, project) in projects)
        {
            foreach (var hook in project.OpLogHooks)
            {
                current.Add(hook.Id);
                if (_knownHooks.TryAdd(hook.Id, projectId))
                {
                    _unsavedHooks[hook.Id] = projectId;
                    rewinds[projectId] = rewinds.TryGetValue(projectId, out var earliest) && earliest <= hook.UpdatedAt ? earliest : hook.UpdatedAt;
                }
            }
        }

        foreach (var hookId in _knownHooks.Keys.Where(id => !current.Contains(id)).ToArray())
        {
            _knownHooks.Remove(hookId);
            _unsavedHooks[hookId] = null;
        }

        _projects = projects;
        Volatile.Write(ref _activeProjects, projects.Where(static pair => pair.Value.OpLogHooks.Length > 0).Select(static pair => pair.Key).ToFrozenSet(StringComparer.Ordinal));
        foreach (var key in _cursors.Keys.ToArray())
        {
            if (TryParseDatabaseKey(key, out var projectId, out _) && !IsActive(projectId))
            {
                DropCursor(key);
            }
        }

        if (rewinds.Count == 0)
        {
            return true;
        }

        var onDisk = engine.ListDatabaseKeys();
        foreach (var (projectId, since) in rewinds)
        {
            var prefix = $"{ProjectDatabasePrefix}{projectId}_";
            HashSet<string> keys = [.. onDisk.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)), .. _cursors.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))];
            foreach (var key in keys)
            {
                await RewindAsync(key, since, cancellationToken);
                _dirty.TryAdd(key, 0);
            }
        }

        return true;
    }

    private async ValueTask RewindAsync(string databaseKey, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var found = await engine.FindOriginOpLogStartAsync(databaseKey, engine.NodeId, SeekFrom(since), cancellationToken);
        var start = found switch
        {
            OpLogStart located => located,
            DatabaseNotLocal => null,
            TerraScale.Engine.StorageFailure failure => SkipRewind(failure.Detail),
        };
        if (start is null)
        {
            DropCursor(databaseKey);
        }
        else if (!_cursors.TryGetValue(databaseKey, out var cursor))
        {
            SetCursor(databaseKey, new WebhookCursor(start.AfterSeq, start.RestoreEpoch));
        }
        else if (cursor.RestoreEpoch != start.RestoreEpoch)
        {
            DropCursor(databaseKey);
        }
        else if (start.AfterSeq < cursor.Seq)
        {
            SetCursor(databaseKey, cursor with { Seq = start.AfterSeq });
        }
    }

    private OpLogStart? SkipRewind(string detail)
    {
        LogStorageFailed(logger, detail);
        return null;
    }

    private bool IsActive(string projectId) =>
        _projects.TryGetValue(projectId, out var project) && project.OpLogHooks.Length > 0;

    private void SetCursor(string databaseKey, WebhookCursor cursor)
    {
        _cursors[databaseKey] = cursor;
        _unsavedCursors[databaseKey] = cursor;
    }

    private void DropCursor(string databaseKey)
    {
        if (_cursors.Remove(databaseKey))
        {
            _unsavedCursors[databaseKey] = null;
        }
    }

    private async ValueTask<bool> SaveOutboxAsync(bool stopping, CancellationToken cancellationToken)
    {
        if (stopping)
        {
            _unsavedMeta[WebhookOutboxCursors.CleanStopKey] = "1";
        }

        if (_unsavedCursors.Count == 0 && _unsavedHooks.Count == 0 && _unsavedMeta.Count == 0)
        {
            return true;
        }

        var saved = await _outboxCursors.SaveAsync(new WebhookOutboxChanges(_unsavedCursors, _unsavedHooks, _unsavedMeta), cancellationToken);
        return saved switch
        {
            WebhookCursorsSaved => ClearUnsaved(),
            WebhookStorageFailure failure => Failed(failure.Message),
        };
    }

    private bool ClearUnsaved()
    {
        _unsavedCursors.Clear();
        _unsavedHooks.Clear();
        _unsavedMeta.Clear();
        return true;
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
                projects[group.Key] = new OutboxProject(opLog, created, opLog.Length > 0 ? opLog.Min(static hook => hook.CreatedAt) : DateTimeOffset.MaxValue);
            }
        }

        return projects;
    }
}
