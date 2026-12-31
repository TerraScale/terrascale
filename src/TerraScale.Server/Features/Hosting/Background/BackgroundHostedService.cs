using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed partial class BackgroundHostedService : BackgroundService
{
    private readonly SystemStore _system;
    private readonly IBackgroundAppSource _appSource;
    private readonly IBackgroundCluster _cluster;
    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly BackgroundAppRegistry _registry;
    private readonly BackgroundScheduler _scheduler;
    private readonly TimeProvider _time;
    private readonly TimeSpan _stopGrace;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly CancellationTokenSource _work = new();
    private readonly BackgroundCronRunner _cronRunner;
    private readonly BackgroundQueueRunner _queueRunner;
    private readonly QueueAuthority _authority;
    private readonly QueueService _queues;
    private readonly BackgroundJobRunner _jobRunner;
    private readonly ILogger<BackgroundHostedService> _logger;
    private readonly Func<AppKey, AppQueueBinding, CancellationToken, ValueTask<string?>> _resolveEngineKey;

    private IDisposable? _releaseSub;
    private IDisposable? _localCommitSub;
    private IDisposable? _remoteApplySub;
    private IDisposable? _restoredSub;
    private CancellationToken _stoppingToken;

    public BackgroundHostedService(
        SystemStore system,
        IBackgroundAppSource appSource,
        IBackgroundCluster cluster,
        IBackgroundQueueSource queueSource,
        QueueAuthority authority,
        QueueService queues,
        IBackgroundInvoker invoker,
        AppTickStore tickStore,
        AppJobStore jobStore,
        DocumentEngine engine,
        HostingDatabase database,
        TimeProvider time,
        BackgroundOptions options,
        IHostApplicationLifetime lifetime,
        ILogger<BackgroundHostedService> logger,
        BackgroundWebLoad? webLoad = null,
        Func<AppKey, AppQueueBinding, CancellationToken, ValueTask<string?>>? resolveEngineKey = null,
        IBackgroundTenancy? tenancy = null,
        IBackgroundReleaseResolver? releaseResolver = null)
    {
        _system = system;
        _appSource = appSource;
        _cluster = cluster;
        _engine = engine;
        _time = time;
        _stopGrace = options.StopGrace;
        _lifetime = lifetime;
        _database = database;
        _logger = logger;
        _resolveEngineKey = resolveEngineKey ?? DefaultResolveEngineKey;
        _registry = new BackgroundAppRegistry();
        _scheduler = new BackgroundScheduler(
            options,
            webLoad is null ? null : () => webLoad.Current >= options.WebPressureThreshold);
        _cronRunner = new BackgroundCronRunner(_registry, cluster, invoker, _scheduler, tickStore, engine, database, time, options, logger, tenancy, releaseResolver);
        _authority = authority;
        _queues = queues;
        _queueRunner = new BackgroundQueueRunner(_registry, queueSource, invoker, _scheduler, time, options, logger, tenancy, releaseResolver);
        _jobRunner = new BackgroundJobRunner(_registry, appSource, cluster, invoker, _scheduler, jobStore, engine, database, time, options, logger, tenancy, releaseResolver);

        _registry.AppChanged += OnAppChanged;
    }

    public BackgroundAppRegistry Registry => _registry;
    public BackgroundCronRunner CronRunner => _cronRunner;
    public BackgroundQueueRunner QueueRunner => _queueRunner;
    public BackgroundJobRunner JobRunner => _jobRunner;
    public BackgroundScheduler Scheduler => _scheduler;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lifetime.ApplicationStopping);
        stoppingToken = stop.Token;
        _stoppingToken = stoppingToken;
        _scheduler.Bind(stoppingToken, _work.Token);

        _authority.OwnerChanged += _queueRunner.OnOwnerChanged;
        _queues.QueueChanged += _queueRunner.OnQueueChanged;
        _releaseSub = _appSource.Subscribe(OnReleaseChanged);
        _localCommitSub = _engine.AddLocalCommitListener(OnCommitted);
        _remoteApplySub = _engine.AddRemoteApplyListener(OnCommitted);
        _restoredSub = _engine.AddDatabaseRestoredListener(OnRestored);

        try
        {
            await LoadAllAppsAsync(stoppingToken).ConfigureAwait(false);
            await Task.WhenAll(
                _cronRunner.RunAsync(stoppingToken),
                RunQueuesWhenReadyAsync(stoppingToken),
                _jobRunner.RunAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            DisposeSubscriptions();
            var running = _scheduler.DrainAsync();
            await Task.WhenAny(running, Task.Delay(_stopGrace, _time, CancellationToken.None)).ConfigureAwait(false);
            await _work.CancelAsync().ConfigureAwait(false);
            await running.ConfigureAwait(false);
        }
    }

    private async Task RunQueuesWhenReadyAsync(CancellationToken stoppingToken)
    {
        await _authority.WaitReadyAsync(stoppingToken).ConfigureAwait(false);
        await _queueRunner.RunAsync(stoppingToken).ConfigureAwait(false);
    }

    public async Task ReloadAllAsync(CancellationToken cancellationToken) =>
        await LoadAllAppsAsync(cancellationToken).ConfigureAwait(false);

    public async Task RefreshAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        var generation = _registry.NextGeneration(key.Id);
        _cluster.InvalidateRegions(key);
        var loaded = await _appSource.GetCurrentAsync(key, cancellationToken).ConfigureAwait(false);
        switch (loaded)
        {
            case AppReleaseLookupEntry entry when !entry.Release.NeedsRedeploy && entry.Release.Manifest is { ValueKind: JsonValueKind.Object } manifestEl:
                var parsed = AppManifestReader.Read(manifestEl, BackgroundAppSource.PermissiveLimits);
                switch (parsed)
                {
                    case AppManifest manifest:
                        var snapshot = new BackgroundAppSnapshot(entry.Key, entry.Release.Version, manifest, entry.UpdatedAt);
                        var queues = await ResolveQueuesAsync(snapshot, cancellationToken).ConfigureAwait(false);
                        _registry.ApplySnapshot(generation, snapshot, queues);
                        break;
                    case HostingError:
                        _registry.Remove(generation, key);
                        break;
                }

                break;
            case AppReleaseLookupEntry:
                _registry.Remove(generation, key);
                break;
            case HostingError:
                _registry.Remove(generation, key);
                break;
        }
    }

    public override void Dispose()
    {
        DisposeSubscriptions();
        base.Dispose();
        _work.Dispose();
    }

    private async Task LoadAllAppsAsync(CancellationToken cancellationToken)
    {
        var snapshots = await _appSource.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<(BackgroundAppSnapshot, IReadOnlyList<BackgroundQueueTarget>)>();

        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];
            if (snapshot.Manifest.Crons.Count == 0 && snapshot.Manifest.Queues.Count == 0)
            {
                continue;
            }

            var queues = await ResolveQueuesAsync(snapshot, cancellationToken).ConfigureAwait(false);
            items.Add((snapshot, queues));
        }

        _registry.ReplaceAll(items);
    }

    private async ValueTask<IReadOnlyList<BackgroundQueueTarget>> ResolveQueuesAsync(
        BackgroundAppSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Manifest.Queues.Count == 0)
        {
            return [];
        }

        var result = new List<BackgroundQueueTarget>(snapshot.Manifest.Queues.Count);
        for (var i = 0; i < snapshot.Manifest.Queues.Count; i++)
        {
            var q = snapshot.Manifest.Queues[i];
            var engineKey = await _resolveEngineKey(snapshot.Key, q, cancellationToken).ConfigureAwait(false)
                ?? await _appSource.ResolveQueueEngineKeyAsync(snapshot.Key, q, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(engineKey))
            {
                var dbName = BackgroundAppSource.ResolveDatabaseName(snapshot.Manifest, q.Database);
                if (string.IsNullOrEmpty(dbName))
                {
                    continue;
                }

                engineKey = SystemStore.ResolveEngineKey(snapshot.Key.ProjectId, dbName);
            }

            var boundName = BackgroundAppSource.ResolveDatabaseName(snapshot.Manifest, q.Database);
            if (string.IsNullOrEmpty(boundName)
                || await _system.GetDatabaseByNameAsync(snapshot.Key.ProjectId, boundName, cancellationToken).ConfigureAwait(false) is not DatabaseInfo record
                || !DatabaseReadiness.IsReady(record)
                || !string.Equals(engineKey, SystemStore.ResolveEngineKey(snapshot.Key.ProjectId, record.Name), StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(new BackgroundQueueTarget(
                snapshot.Key,
                q.Name,
                q.Database,
                engineKey,
                q.Export,
                q.MaxAttempts,
                Math.Max(1, q.Concurrency)));
        }

        return result;
    }

    private void OnAppChanged(AppKey key, BackgroundAppSnapshot? previous, BackgroundAppSnapshot? current)
    {
        _cronRunner.OnAppChanged(key, previous, current);
        _queueRunner.OnAppChanged(key, previous, current);
    }

    private void OnReleaseChanged(AppReleaseChanged change)
    {
        if (_stoppingToken.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAppAsync(change.Key, _stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRefreshFailed(_logger, change.Key.Id, ex);
            }
        });
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == _database.DatabaseKey && batch.Entries.Any(static entry => entry.Collection == Abuse.AppSuspensionStore.Collection))
        {
            ScheduleReload();
        }

        _jobRunner.OnCommitted(batch);
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        _queueRunner.OnOwnerChanged();
        if (!string.Equals(restored.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal)
            || _stoppingToken.IsCancellationRequested)
        {
            return;
        }

        ScheduleReload();
    }

    private void ScheduleReload()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await LoadAllAppsAsync(_stoppingToken).ConfigureAwait(false);
                _jobRunner.MarkDirty();
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogReloadFailed(_logger, ex);
            }
        });
    }

    private void DisposeSubscriptions()
    {
        _authority.OwnerChanged -= _queueRunner.OnOwnerChanged;
        _queues.QueueChanged -= _queueRunner.OnQueueChanged;
        Interlocked.Exchange(ref _releaseSub, null)?.Dispose();
        Interlocked.Exchange(ref _localCommitSub, null)?.Dispose();
        Interlocked.Exchange(ref _remoteApplySub, null)?.Dispose();
        Interlocked.Exchange(ref _restoredSub, null)?.Dispose();
    }

    private static ValueTask<string?> DefaultResolveEngineKey(AppKey key, AppQueueBinding queue, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(null);

    [LoggerMessage(EventId = 7814, Level = LogLevel.Warning, Message = "Background app refresh failed for {AppId}")]
    private static partial void LogRefreshFailed(ILogger logger, string appId, Exception exception);

    [LoggerMessage(EventId = 7815, Level = LogLevel.Warning, Message = "Background app reload after restore failed")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);
}
