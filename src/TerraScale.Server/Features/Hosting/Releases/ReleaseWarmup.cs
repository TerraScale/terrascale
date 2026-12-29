using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed record ReleaseWarmupStatus(
    string? ServingVersion,
    string? WarmingVersion,
    DateTimeOffset? WarmingSince,
    bool IsWarming);

public sealed partial class ReleaseWarmup : IHostedService, IDisposable
{
    public static readonly TimeSpan DefaultMaxWarmupWait = TimeSpan.FromSeconds(60);

    private static readonly AppPlanLimits RuntimeCeiling = new(
        MaxApps: int.MaxValue,
        MemoryMb: 4096,
        Timeout: TimeSpan.FromHours(1),
        Concurrency: 1024,
        MaxUploadBytes: long.MaxValue);

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
    ];

    private readonly AppReleaseCache _releaseCache;
    private readonly AppReleaseStore _releaseStore;
    private readonly AppModuleCache _moduleCache;
    private readonly AppPrecompiler _precompiler;
    private readonly TimeProvider _time;
    private readonly ILogger<ReleaseWarmup> _logger;
    private readonly TimeSpan _maxWarmupWait;
    private readonly ConcurrentDictionary<string, AppWarmupSlot> _slots = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private IDisposable? _subscription;
    private int _disposed;

    public ReleaseWarmup(
        AppReleaseCache releaseCache,
        AppReleaseStore releaseStore,
        AppModuleCache moduleCache,
        AppPrecompiler precompiler,
        TimeProvider time,
        ILogger<ReleaseWarmup> logger,
        TimeSpan? maxWarmupWait = null)
    {
        ArgumentNullException.ThrowIfNull(releaseCache);
        ArgumentNullException.ThrowIfNull(releaseStore);
        ArgumentNullException.ThrowIfNull(moduleCache);
        ArgumentNullException.ThrowIfNull(precompiler);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _releaseCache = releaseCache;
        _releaseStore = releaseStore;
        _moduleCache = moduleCache;
        _precompiler = precompiler;
        _time = time;
        _logger = logger;
        _maxWarmupWait = maxWarmupWait ?? DefaultMaxWarmupWait;
        if (_maxWarmupWait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWarmupWait));
        }
    }

    public TimeSpan MaxWarmupWait => _maxWarmupWait;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 0 && _subscription is null)
        {
            _subscription = _releaseCache.Subscribe(OnReleaseChanged);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopAll();
        return Task.CompletedTask;
    }

    public bool NotifyBlobUploaded(AppKey key, string sha256) =>
        _precompiler.EnqueueBlob(key, sha256);

    public bool NotifyBlobUploaded(AppKey key, string sha256, byte[] verifiedBytes) =>
        _precompiler.EnqueueBlob(key, sha256, verifiedBytes);

    public void MarkWarm(AppReleaseLookupEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var slot = _slots.GetOrAdd(entry.Key.Id, static _ => new AppWarmupSlot());
        CancellationTokenSource? toCancel = null;
        TaskCompletionSource<bool>? toComplete = null;

        lock (slot.Gate)
        {
            slot.WarmEntry = entry;
            if (slot.Pending is { } pending)
            {
                if (string.Equals(pending.Version, entry.Release.Version, StringComparison.Ordinal))
                {
                    toComplete = pending.Ready;
                }

                toCancel = pending.Cts;
                slot.Pending = null;
            }
        }

        if (entry.Release is { NeedsRedeploy: false, ModuleSha256: { } sha256 }
            && TryBuildSource(entry.Key, entry.Release, sha256) is { } source)
        {
            _precompiler.MarkWarm(source);
        }

        toComplete?.TrySetResult(true);
        CancelAndDisposeSafe(toCancel);
    }

    public AppReleaseLookupEntry SelectForServing(AppReleaseLookupEntry selected, string? previewVersion)
    {
        ArgumentNullException.ThrowIfNull(selected);
        if (!string.IsNullOrEmpty(previewVersion))
        {
            return selected;
        }

        if (selected.Release.NeedsRedeploy || selected.Release.ModuleSha256 is not { } moduleSha256)
        {
            return selected;
        }

        var source = TryBuildSource(selected.Key, selected.Release, moduleSha256);
        if (source is null)
        {
            return selected;
        }

        var slot = _slots.GetOrAdd(selected.Key.Id, static _ => new AppWarmupSlot());
        var now = _time.GetUtcNow();
        var alreadyWarm = _precompiler.IsWarm(source);
        PendingWarmup? toLaunch = null;
        CancellationTokenSource? toCancel = null;
        TaskCompletionSource<bool>? toComplete = null;
        AppReleaseLookupEntry chosen;

        lock (slot.Gate)
        {
            if (alreadyWarm)
            {
                slot.WarmEntry = selected;
                if (slot.Pending is { } existing)
                {
                    if (string.Equals(existing.Version, selected.Release.Version, StringComparison.Ordinal))
                    {
                        toComplete = existing.Ready;
                    }

                    toCancel = existing.Cts;
                    slot.Pending = null;
                }

                chosen = selected;
            }
            else if (slot.WarmEntry is { } previous
                && !string.Equals(previous.Release.Version, selected.Release.Version, StringComparison.Ordinal))
            {
                if (slot.Pending is null || !string.Equals(slot.Pending.Version, selected.Release.Version, StringComparison.Ordinal))
                {
                    toCancel = slot.Pending?.Cts;
                    toLaunch = CreatePending(selected.Release.Version, now);
                    slot.Pending = toLaunch;
                }

                var elapsed = now - slot.Pending.StartedAt;
                if (elapsed < _maxWarmupWait)
                {
                    chosen = previous;
                }
                else
                {
                    toCancel = slot.Pending.Cts;
                    slot.Pending = null;
                    slot.WarmEntry = selected;
                    chosen = selected;
                }
            }
            else
            {
                if (slot.WarmEntry is null)
                {
                    slot.WarmEntry = selected;
                }

                chosen = selected;
            }
        }

        toComplete?.TrySetResult(true);
        CancelAndDisposeSafe(toCancel);
        if (toLaunch is not null)
        {
            StartEntryWarmup(selected, source, slot, toLaunch);
        }

        return chosen;
    }

    public async ValueTask<bool> WaitUntilWarmAsync(AppKey key, string version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_slots.TryGetValue(key.Id, out var slot))
        {
            return false;
        }

        Task<bool>? task = null;
        lock (slot.Gate)
        {
            if (slot.WarmEntry is { } warm && string.Equals(warm.Release.Version, version, StringComparison.Ordinal))
            {
                return true;
            }

            if (slot.Pending is { } pending && string.Equals(pending.Version, version, StringComparison.Ordinal))
            {
                task = pending.Ready.Task;
            }
        }

        return task is not null && await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ReleaseWarmupStatus GetStatus(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_slots.TryGetValue(key.Id, out var slot))
        {
            return new ReleaseWarmupStatus(null, null, null, false);
        }

        lock (slot.Gate)
        {
            return new ReleaseWarmupStatus(
                slot.WarmEntry?.Release.Version,
                slot.Pending?.Version,
                slot.Pending?.StartedAt,
                slot.Pending is not null);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopAll();
        _shutdown.Dispose();
    }

    internal async ValueTask<AppReleaseLookupResult> SelectAsync(
        IAppReleaseSelector inner,
        AppKey key,
        string? previewVersion,
        string visitor,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        var result = await inner.SelectAsync(key, previewVersion, visitor, tenant, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            AppReleaseLookupEntry entry => SelectForServing(entry, previewVersion),
            HostingError error => error,
        };
    }

    private void OnReleaseChanged(AppReleaseChanged change)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (string.IsNullOrEmpty(change.Version))
        {
            if (_slots.TryRemove(change.Key.Id, out var removed))
            {
                CancellationTokenSource? cts = null;
                TaskCompletionSource<bool>? ready = null;
                lock (removed.Gate)
                {
                    if (removed.Pending is { } pending)
                    {
                        cts = pending.Cts;
                        ready = pending.Ready;
                        removed.Pending = null;
                    }

                    removed.WarmEntry = null;
                }

                ready?.TrySetResult(false);
                CancelAndDisposeSafe(cts);
            }

            return;
        }

        var slot = _slots.GetOrAdd(change.Key.Id, static _ => new AppWarmupSlot());
        PendingWarmup? toLaunch = null;
        CancellationTokenSource? toCancel = null;
        var now = _time.GetUtcNow();

        lock (slot.Gate)
        {
            if (slot.WarmEntry is { } warm && string.Equals(warm.Release.Version, change.Version, StringComparison.Ordinal))
            {
                return;
            }

            if (slot.Pending is { } existing && string.Equals(existing.Version, change.Version, StringComparison.Ordinal))
            {
                return;
            }

            toCancel = slot.Pending?.Cts;
            toLaunch = CreatePending(change.Version, now);
            slot.Pending = toLaunch;
        }

        CancelAndDisposeSafe(toCancel);
        StartStoreWarmup(change.Key, slot, toLaunch);
    }

    private PendingWarmup CreatePending(string version, DateTimeOffset startedAt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        return new PendingWarmup(version, startedAt, cts);
    }

    private void StartEntryWarmup(
        AppReleaseLookupEntry entry,
        AppModuleSource source,
        AppWarmupSlot slot,
        PendingWarmup pending)
    {
        _ = Task.Run(() => WarmEntryAsync(entry, source, slot, pending), CancellationToken.None);
    }

    private void StartStoreWarmup(AppKey key, AppWarmupSlot slot, PendingWarmup pending)
    {
        _ = Task.Run(() => WarmFromStoreAsync(key, slot, pending), CancellationToken.None);
    }

    private async Task WarmFromStoreAsync(AppKey key, AppWarmupSlot slot, PendingWarmup pending)
    {
        var token = pending.Cts.Token;
        try
        {
            for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
            {
                if (token.IsCancellationRequested || _time.GetUtcNow() - pending.StartedAt >= _maxWarmupWait)
                {
                    FinishPendingFailure(slot, pending);
                    return;
                }

                var loaded = await _releaseStore.GetAsync(key, token).ConfigureAwait(false);
                AppReleaseAppRecord? record = loaded switch
                {
                    AppReleaseAppRecord found => found,
                    HostingError => null,
                };
                if (record is null)
                {
                    if (!await DelayRetryAsync(attempt, token).ConfigureAwait(false))
                    {
                        FinishPendingFailure(slot, pending);
                        return;
                    }

                    continue;
                }

                var release = FindRelease(record, pending.Version);
                if (release is null || release.NeedsRedeploy || release.ModuleSha256 is not { } moduleSha256)
                {
                    FinishPendingFailure(slot, pending);
                    return;
                }

                var source = TryBuildSource(key, release, moduleSha256);
                if (source is null)
                {
                    FinishPendingFailure(slot, pending);
                    return;
                }

                var entry = new AppReleaseLookupEntry(key, release, record.UpdatedAt);
                var warmed = await _precompiler.WarmIntoCacheAsync(_moduleCache, source, token).ConfigureAwait(false);
                if (warmed is HostingSuccess)
                {
                    PromoteWarm(slot, pending, entry);
                    return;
                }

                if (!await DelayRetryAsync(attempt, token).ConfigureAwait(false))
                {
                    WarmupFailed(_logger, key.Id, pending.Version);
                    FinishPendingFailure(slot, pending);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            pending.Ready.TrySetResult(false);
        }
        catch (Exception)
        {
            WarmupFailed(_logger, key.Id, pending.Version);
            FinishPendingFailure(slot, pending);
        }
    }

    private async Task WarmEntryAsync(
        AppReleaseLookupEntry entry,
        AppModuleSource source,
        AppWarmupSlot slot,
        PendingWarmup pending)
    {
        var token = pending.Cts.Token;
        try
        {
            for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
            {
                if (token.IsCancellationRequested || _time.GetUtcNow() - pending.StartedAt >= _maxWarmupWait)
                {
                    FinishPendingFailure(slot, pending);
                    return;
                }

                var warmed = await _precompiler.WarmIntoCacheAsync(_moduleCache, source, token).ConfigureAwait(false);
                if (warmed is HostingSuccess)
                {
                    PromoteWarm(slot, pending, entry);
                    return;
                }

                if (!await DelayRetryAsync(attempt, token).ConfigureAwait(false))
                {
                    WarmupFailed(_logger, entry.Key.Id, pending.Version);
                    FinishPendingFailure(slot, pending);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            pending.Ready.TrySetResult(false);
        }
        catch (Exception)
        {
            WarmupFailed(_logger, entry.Key.Id, pending.Version);
            FinishPendingFailure(slot, pending);
        }
    }

    private async ValueTask<bool> DelayRetryAsync(int attempt, CancellationToken token)
    {
        if (attempt >= RetryDelays.Length)
        {
            return false;
        }

        await Task.Delay(RetryDelays[attempt], _time, token).ConfigureAwait(false);
        return true;
    }

    private static void PromoteWarm(AppWarmupSlot slot, PendingWarmup pending, AppReleaseLookupEntry entry)
    {
        CancellationTokenSource? toDispose = null;
        lock (slot.Gate)
        {
            if (ReferenceEquals(slot.Pending, pending))
            {
                slot.WarmEntry = entry;
                slot.Pending = null;
                toDispose = pending.Cts;
            }
        }

        pending.Ready.TrySetResult(true);
        DisposeSafe(toDispose);
    }

    private static void FinishPendingFailure(AppWarmupSlot slot, PendingWarmup pending)
    {
        pending.Ready.TrySetResult(false);
    }

    private void StopAll()
    {
        var sub = Interlocked.Exchange(ref _subscription, null);
        sub?.Dispose();
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var slot in _slots.Values)
        {
            CancellationTokenSource? cts = null;
            TaskCompletionSource<bool>? ready = null;
            lock (slot.Gate)
            {
                if (slot.Pending is { } pending)
                {
                    cts = pending.Cts;
                    ready = pending.Ready;
                    slot.Pending = null;
                }
            }

            ready?.TrySetResult(false);
            CancelAndDisposeSafe(cts);
        }
    }

    private static AppReleaseRecord? FindRelease(AppReleaseAppRecord record, string version)
    {
        for (var i = 0; i < record.Releases.Count; i++)
        {
            if (string.Equals(record.Releases[i].Version, version, StringComparison.Ordinal))
            {
                return record.Releases[i];
            }
        }

        return record.Releases.Count > 0 ? record.Releases[0] : null;
    }

    private static AppModuleSource? TryBuildSource(AppKey key, AppReleaseRecord release, string moduleSha256)
    {
        if (release.Manifest is not { ValueKind: JsonValueKind.Object } manifestJson)
        {
            return null;
        }

        var parsed = AppManifestReader.Read(manifestJson, RuntimeCeiling);
        return parsed switch
        {
            AppManifest manifest => new AppModuleSource(key, release.Version, moduleSha256, manifest),
            HostingError => null,
        };
    }

    private static void CancelAndDisposeSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        DisposeSafe(cts);
    }

    private static void DisposeSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background release warmup failed for app {AppId} release {Version}.")]
    private static partial void WarmupFailed(ILogger logger, string appId, string version);

    private sealed class AppWarmupSlot
    {
        public readonly Lock Gate = new();
        public AppReleaseLookupEntry? WarmEntry;
        public PendingWarmup? Pending;
    }

    private sealed class PendingWarmup(string version, DateTimeOffset startedAt, CancellationTokenSource cts)
    {
        public string Version { get; } = version;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal sealed class ReleaseWarmupFeature : IAppHostingFeature
{
    private static readonly AppPlanLimits HintCeiling = new(
        MaxApps: int.MaxValue,
        MemoryMb: 4096,
        Timeout: TimeSpan.FromHours(1),
        Concurrency: 1024,
        MaxUploadBytes: long.MaxValue);

    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(sp =>
        {
            var releaseCache = sp.GetRequiredService<AppReleaseCache>();
            return new AppPrecompiler(
                sp.GetRequiredService<IAppBlobs>(),
                sp.GetRequiredService<WasmtimeModules>().Compile,
                sp.GetRequiredService<TimeProvider>(),
                resolveHints: key => TryReadCachedLimits(releaseCache, key));
        });
        services.AddSingleton<AppModuleCompile>(static sp => sp.GetRequiredService<AppPrecompiler>().Compile);
        services.AddSingleton<AppModuleWarm>(static sp =>
        {
            var precompiler = sp.GetRequiredService<AppPrecompiler>();
            var cache = sp.GetRequiredService<AppModuleCache>();
            return (source, ct) => precompiler.WarmIntoCacheAsync(cache, source, ct);
        });
        services.AddSingleton<ReleaseWarmup>();
        services.AddHostedService(static sp => sp.GetRequiredService<ReleaseWarmup>());
    }

    private static AppManifestLimits? TryReadCachedLimits(AppReleaseCache cache, AppKey key)
    {
        if (!cache.TryGetCached(key, out var entry)
            || entry?.Release is not { NeedsRedeploy: false, Manifest: { ValueKind: JsonValueKind.Object } json })
        {
            return null;
        }

        return AppManifestReader.Read(json, HintCeiling) switch
        {
            AppManifest manifest => manifest.Limits,
            HostingError => null,
        };
    }
}
