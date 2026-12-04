namespace TerraScale.Server.Infrastructure.ObjectStorage;

public readonly record struct S3ProbeDisabled;

public readonly record struct S3ProbeHealthy(DateTimeOffset CheckedAt, double LatencyMs);

public readonly record struct S3ProbeUnhealthy(DateTimeOffset CheckedAt, int StatusCode, string Code);

public readonly union S3ProbeResult(S3ProbeDisabled, S3ProbeHealthy, S3ProbeUnhealthy);

public sealed class S3HealthProbe(S3ObjectClient client, TimeProvider timeProvider) : IDisposable
{
    public static readonly TimeSpan HealthyTtl = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan UnhealthyTtl = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _state = new();
    private S3ProbeResult? _cached;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public bool IsEnabled => client.IsEnabled;

    public S3ProbeResult? Last
    {
        get
        {
            lock (_state)
            {
                return _cached;
            }
        }
    }

    public async ValueTask<S3ProbeResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (!client.IsEnabled)
        {
            return new S3ProbeDisabled();
        }

        if (Fresh() is { } fresh)
        {
            return fresh;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Fresh() is { } raced)
            {
                return raced;
            }

            var result = await ProbeAsync(cancellationToken);
            var ttl = result is S3ProbeHealthy ? HealthyTtl : UnhealthyTtl;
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

    private S3ProbeResult? Fresh()
    {
        lock (_state)
        {
            return _cached is { } cached && timeProvider.GetUtcNow() < _expiresAt ? cached : null;
        }
    }

    private async ValueTask<S3ProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ProbeTimeout);
        try
        {
            var listed = await client.ListObjectsAsync(string.Empty, 1, deadline.Token);
            var now = timeProvider.GetUtcNow();
            return listed switch
            {
                S3ObjectList => new S3ProbeHealthy(now, timeProvider.GetElapsedTime(started).TotalMilliseconds),
                S3Error error => new S3ProbeUnhealthy(now, error.StatusCode, error.Code),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new S3ProbeUnhealthy(timeProvider.GetUtcNow(), StatusCodes.Status504GatewayTimeout, "timeout");
        }
    }

    public void Dispose() => _gate.Dispose();
}
