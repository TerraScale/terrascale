namespace TerraScale.Hosting;

public enum AppInstances
{
    Fresh,
    Reuse,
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
public sealed record AppDatabaseBinding(string? Name, bool Tenant, AppAccess Access);
public sealed record AppBucketBinding(string Name, AppAccess Access);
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
    IReadOnlyList<AppQueueBinding> Queues);

public readonly union AppManifestResult(AppManifest, HostingError);
