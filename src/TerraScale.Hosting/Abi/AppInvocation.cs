using System.Text.Json;

namespace TerraScale.Hosting;

public enum AppTrigger
{
    Http,
    Upload,
    Live,
    Proxy,
    Socket,
    Cron,
    Queue,
    Job,
    Payment,
    Preflight,
    AppCall,
    Describe,
}

public sealed record AppCaller(string Id, string? Email);
public sealed record AppTenant(string Id, string ExternalId, string? Slug);
public sealed record AppPlanLimits(int MaxApps, int MemoryMb, TimeSpan Timeout, int Concurrency, long MaxUploadBytes)
{
    public const long DefaultUploadBytes = 98_900_000;
}

public delegate ValueTask<AppPlanLimits> ResolveAppLimits(string projectId, CancellationToken cancellationToken);

public sealed class AppInvocation(
    AppKey key, string version, AppManifest manifest, AppTrigger trigger, AppCaller? user, AppTenant? tenant, DateTimeOffset deadline)
{
    private int calls;
    private long bytes;

    public AppKey Key { get; } = key;
    public string Version { get; } = version;
    public AppManifest Manifest { get; } = manifest;
    public AppTrigger Trigger { get; } = trigger;
    public AppCaller? User { get; } = user;
    public AppTenant? Tenant { get; } = tenant;
    public DateTimeOffset Deadline { get; } = deadline;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string? SelectedTenant { get; set; }
    public int LogLines { get; set; }
    public AppInvocation? Caller { get; init; }
    public AppTrace? Trace { get; init; }
    public int Depth => Caller is null ? 0 : Caller.Depth + 1;

    public bool TryCharge(int size)
    {
        var allowed = true;
        for (var current = this; current is not null; current = current.Caller)
        {
            allowed &= current.ChargeOwn(size);
        }

        return allowed;
    }

    private bool ChargeOwn(int size)
    {
        var withinCalls = Interlocked.Increment(ref calls) <= AppPlatformLimits.MaxHostCalls;
        var withinBytes = Interlocked.Add(ref bytes, size) <= AppPlatformLimits.MaxHostBytes;
        return withinCalls && withinBytes;
    }
}

public sealed record AppCall(string Export, JsonElement Meta, ReadOnlyMemory<byte> Body = default);
public sealed record AppCallOutput(JsonElement Meta, ReadOnlyMemory<byte> Body);
public readonly union AppCallResult(AppCallOutput, HostingError);

public static class AppPlatformLimits
{
    public const int Abi = 2;
    public const int MaxModuleBytes = 64 * 1024 * 1024;
    public const long MaxAssetBundleBytes = 128L * 1024 * 1024;
    public const int MaxAssets = 10_000;
    public const int MaxMetaBytes = 1024 * 1024;
    public const int MaxRequestBytes = 8 * 1024 * 1024;
    public const int MaxResponseBytes = 32 * 1024 * 1024;
    public const int MaxHostCalls = 1000;
    public const int MaxHostCallBytes = 8 * 1024 * 1024;
    public const int MaxFileCallBytes = 32 * 1024 * 1024;
    public const long MaxHostBytes = 64L * 1024 * 1024;
    public const int MaxFetchBytes = 16 * 1024 * 1024;
    public const int MaxSecretBytes = 64 * 1024;
    public const int MaxStateBytes = 16 * 1024;
    public const int MaxSocketMessageBytes = 64 * 1024;
    public const int MaxLogLines = 200;
    public const int MaxCallDepth = 4;
    public const int MaxErrorText = 4096;
    public const int MaxCallsPerInstance = 1000;
}
