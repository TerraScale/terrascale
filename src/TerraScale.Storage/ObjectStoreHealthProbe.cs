using System.Net;

namespace TerraScale.Storage;

public readonly record struct StorageProbeDisabled;

public readonly record struct StorageProbeHealthy(DateTimeOffset CheckedAt, double LatencyMs);

public readonly record struct StorageProbeUnhealthy(DateTimeOffset CheckedAt, int StatusCode, string Code);

public readonly union StorageProbeResult(StorageProbeDisabled, StorageProbeHealthy, StorageProbeUnhealthy);

public sealed class ObjectStoreHealthProbe(ObjectStoreClient client, TimeProvider timeProvider) : IDisposable
{
    public static readonly TimeSpan HealthyTtl = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan UnhealthyTtl = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private static readonly ObjectListOptions ProbeOptions = new(Prefix: string.Empty, Delimiter: null, ContinuationToken: null, MaxKeys: 1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _state = new();
    private StorageProbeResult? _cached;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;
    private int _refreshing;
    private int _disposed;

    public bool IsEnabled => client.IsEnabled;

    public LatencySnapshot? OperationLatency => client.OperationLatency;

    public StorageProbeResult? Last
    {
        get
        {
            lock (_state)
            {
                return _cached;
            }
        }
    }

    public StorageProbeResult? PeekAndRefresh(CancellationToken shutdownToken = default)
    {
        if (!client.IsEnabled)
        {
            return new StorageProbeDisabled();
        }

        if (Fresh() is { } fresh)
        {
            return fresh;
        }

        if (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _refreshing, 1) == 0)
        {
            _ = Task.Run(() => RefreshInBackgroundAsync(shutdownToken), CancellationToken.None);
        }

        return Last;
    }

    public async ValueTask<StorageProbeResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!client.IsEnabled)
        {
            return new StorageProbeDisabled();
        }

        if (Fresh() is { } fresh)
        {
            return fresh;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Fresh() is { } raced)
            {
                return raced;
            }

            var result = await ProbeAsync(cancellationToken).ConfigureAwait(false);
            var ttl = result is StorageProbeHealthy ? HealthyTtl : UnhealthyTtl;
            lock (_state)
            {
                _cached = result;
                _expiresAt = timeProvider.GetUtcNow() + ttl;
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        _gate.Dispose();
    }

    private async Task RefreshInBackgroundAsync(CancellationToken shutdownToken)
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && !shutdownToken.IsCancellationRequested)
            {
                await CheckAsync(shutdownToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private StorageProbeResult? Fresh()
    {
        var now = timeProvider.GetUtcNow();
        lock (_state)
        {
            if (_cached is { } cached && now < _expiresAt)
            {
                return cached;
            }
        }

        if (client.TryGetRecentHealthy(HealthyTtl, out var checkedAt, out var latencyMs))
        {
            var healthy = new StorageProbeHealthy(checkedAt, latencyMs);
            lock (_state)
            {
                _cached = healthy;
                _expiresAt = checkedAt + HealthyTtl;
            }

            return healthy;
        }

        return null;
    }

    private async ValueTask<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        if (client.Mode == StorageBackendMode.LocalDisk)
        {
            return ProbeLocalDisk(started);
        }

        using var timeout = new CancellationTokenSource(ProbeTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var listed = await client.ListPageAsync(ProbeOptions, linked.Token).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            return listed switch
            {
                ObjectListPage => new StorageProbeHealthy(now, timeProvider.GetElapsedTime(started).TotalMilliseconds),
                StorageError error => new StorageProbeUnhealthy(now, error.StatusCode, error.Code),
            };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new StorageProbeUnhealthy(timeProvider.GetUtcNow(), (int)HttpStatusCode.GatewayTimeout, StorageError.TimeoutCode);
        }
    }

    private StorageProbeResult ProbeLocalDisk(long started)
    {
        var now = timeProvider.GetUtcNow();
        var localDir = client.Config.LocalDirectory;
        if (string.IsNullOrEmpty(localDir))
        {
            return new StorageProbeUnhealthy(now, 0, StorageError.IoCode);
        }

        var bucketRoot = Path.Combine(localDir, client.Config.Bucket);
        try
        {
            if (File.Exists(bucketRoot))
            {
                return new StorageProbeUnhealthy(now, 0, StorageError.IoCode);
            }

            var target = Directory.Exists(bucketRoot) ? bucketRoot : localDir;
            if (Directory.Exists(target))
            {
                using var enumerator = Directory.EnumerateFileSystemEntries(target).GetEnumerator();
                _ = enumerator.MoveNext();
            }
            else if (File.Exists(target))
            {
                return new StorageProbeUnhealthy(now, 0, StorageError.IoCode);
            }

            return new StorageProbeHealthy(now, timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StorageProbeUnhealthy(now, 0, StorageError.IoCode);
        }
    }
}
