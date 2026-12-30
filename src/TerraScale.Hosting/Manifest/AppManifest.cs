namespace TerraScale.Hosting;

public enum AppInstances
{
    Fresh,
    LongLived,
}

public enum AppInstanceKeyMode
{
    None,
    Tenant,
    User,
    Room,
}

public sealed record AppInstanceConfig(
    AppInstances Mode = AppInstances.Fresh,
    AppInstanceKeyMode Key = AppInstanceKeyMode.None,
    int Max = AppInstanceConfig.DefaultMax,
    int Warm = AppInstanceConfig.DefaultWarm,
    int IdleSeconds = AppInstanceConfig.DefaultIdleSeconds,
    int MaxAgeSeconds = AppInstanceConfig.DefaultMaxAgeSeconds)
{
    public const int DefaultMax = 8;
    public const int DefaultWarm = 0;
    public const int MaxWarm = 2;
    public const int DefaultIdleSeconds = 300;
    public const int MinIdleSeconds = 10;
    public const int MaxIdleSeconds = 3600;
    public const int DefaultMaxAgeSeconds = 86_400;
    public const int MinMaxAgeSeconds = 60;
    public const int MaxMaxAgeSeconds = 86_400;

    public static AppInstanceConfig Fresh { get; } = new(AppInstances.Fresh, AppInstanceKeyMode.None, 0, 0, 0, 0);

    public static AppInstanceConfig DefaultLongLived(int concurrency) =>
        new(
            AppInstances.LongLived,
            AppInstanceKeyMode.None,
            Math.Clamp(concurrency, 1, DefaultMax),
            DefaultWarm,
            DefaultIdleSeconds,
            DefaultMaxAgeSeconds);
}

public enum AppAccess
{
    Read,
    Write,
}

public enum AppTenantMode
{
    None,
    Subdomain,
}

public enum AppUploadAccess
{
    User,
    Public,
    Authorize,
}

public sealed record AppManifestLimits(int MemoryMb = 128, int TimeoutMs = 30_000, int Concurrency = 16);
public enum AppDataScope
{
    Unscoped,
    Tenant,
    Shared,
}

public sealed record AppDatabaseBinding(string? Name, bool Tenant, AppAccess Access)
{
    public AppDataScope Scope { get; init; }
    public string TenantField { get; init; } = "tenant_id";
}

public sealed record AppBucketBinding(string Name, AppAccess Access)
{
    public AppDataScope Scope { get; init; }
}

public sealed record AppObservabilityBinding(bool Errors, bool Browser, bool Analytics);
public sealed record AppTenancyBinding(bool Required, string? Feature);
public sealed record AppSharedAssetsBinding(string Bundle, string Path);
public sealed record AppRouteBinding(string Host, string Path, AppTenantMode Tenant, IReadOnlyList<string> Reserved);
public sealed record AppAssetsBinding(string? Directory, string Path);
public sealed record AppUploadBinding(string Path, string Bucket, string Prefix, long MaxBytes, AppUploadAccess Access);
public sealed record AppCronBinding(string Name, string Schedule, string Timezone, string Export);
public sealed record AppQueueBinding(string Name, string Database, string Export, int MaxAttempts, int Concurrency);

public sealed record AppManifest(
    int Abi,
    string Name,
    AbiFormat Wire,
    AppInstances Instances,
    AppManifestLimits Limits,
    IReadOnlyDictionary<string, AppDatabaseBinding> Databases,
    IReadOnlyDictionary<string, AppBucketBinding> Buckets,
    IReadOnlyList<AppRouteBinding> Routes,
    AppAssetsBinding? Assets,
    IReadOnlyList<AppUploadBinding> Uploads,
    IReadOnlyList<string> FetchAllow,
    IReadOnlyList<string> SocketOrigins,
    IReadOnlyList<AppCronBinding> Crons,
    IReadOnlyList<AppQueueBinding> Queues)
{
    public AppTenancyBinding? Tenancy { get; init; }
    public AppObservabilityBinding? Observability { get; init; }
    public IReadOnlyList<string> Exposes { get; init; } = [];
    public IReadOnlyList<AppSharedAssetsBinding> SharedAssets { get; init; } = [];
    public AppInstanceConfig InstanceConfig { get; init; } = AppInstanceConfig.Fresh;

    public AppInstanceConfig EffectiveInstances =>
        Instances == AppInstances.Fresh
            ? AppInstanceConfig.Fresh
            : InstanceConfig.Mode == AppInstances.LongLived
                ? InstanceConfig
                : AppInstanceConfig.DefaultLongLived(Limits.Concurrency);
}

public readonly union AppManifestResult(AppManifest, HostingError);
