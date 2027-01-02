using System.Globalization;
using TerraScale.Engine;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

internal static class FileScope
{
    internal static string? TenantId(HttpContext context) => context.Request.RouteValues["tenantId"] as string;

    internal static string Bucket(HttpContext context, string name) =>
        TenantId(context) is { } tenantId ? FileCatalogStore.TenantBucketName(tenantId, name) : name;

    internal static bool Reserved(string name) => FileCatalogStore.IsManagedBucket(name) || FileCatalogStore.IsTenantBucket(name);
}

public sealed class FileRouteMetadata
{
    public static FileRouteMetadata Instance { get; } = new();

    private FileRouteMetadata()
    {
    }
}

public sealed class FileRouteGate(RequestDelegate next, FileCatalogStore catalog, PeerDiscovery discovery)
{
    private const int RetryAfterSeconds = 5;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.RouteValues["bucket"] is string bucket
            && FileScope.Reserved(bucket.Trim())
            && context.GetEndpoint()?.Metadata.GetMetadata<FileRouteMetadata>() is not null)
        {
            return new ApiErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", $"Bucket '{bucket}' not found.").ExecuteAsync(context);
        }

        if (catalog.LocalWritesSealed
            && !HttpMethods.IsGet(context.Request.Method)
            && !HttpMethods.IsHead(context.Request.Method)
            && IsBucketPath(context.Request.Path.Value)
            && context.GetEndpoint()?.Metadata.GetMetadata<FileRouteMetadata>() is not null)
        {
            return new StorageFailureResult(StorageFailure.Retiring).ExecuteAsync(context);
        }

        if (catalog.FileRoutesOpenLatched
            || !IsBucketPath(context.Request.Path.Value)
            || context.GetEndpoint()?.Metadata.GetMetadata<FileRouteMetadata>() is null)
        {
            return next(context);
        }

        return InvokeSlowAsync(context);
    }

    private static bool IsBucketPath(string? value) =>
        value is { Length: >= 8 }
        && value.AsSpan().Contains("/buckets", StringComparison.OrdinalIgnoreCase);

    private async Task InvokeSlowAsync(HttpContext context)
    {
        var peers = discovery.GetPeers();
        var contacts = new FilePeerContact[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            contacts[i] = new FilePeerContact(peers[i].Node, discovery.FirstContactAt(peers[i].Node));
        }

        var readiness = await catalog.ReadinessAsync(contacts, context.RequestAborted);
        var refusal = readiness switch
        {
            FileRoutesOpen => null,
            FileRoutesImporting => new ApiErrorResult(StatusCodes.Status503ServiceUnavailable, "files_importing", "This node is importing its file catalog; file routes are available when the import completes."),
            FileRoutesSyncing => new ApiErrorResult(StatusCodes.Status503ServiceUnavailable, "files_catalog_syncing", "This node has not received the file catalog from its replication peers yet; retry shortly."),
        };
        if (refusal is null)
        {
            await next(context);
            return;
        }

        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        await refusal.ExecuteAsync(context);
    }
}
