using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public sealed class DescribeManifest(
    AppExecutor executor,
    DescribeManifestStore store,
    TimeProvider time)
{
    private static readonly JsonElement EmptyMeta = JsonSerializer.SerializeToElement(new { }, HostingJson.Options);

    public AppReleaseDescribe AsDelegate() => DescribeAndStoreAsync;

    public async ValueTask<HostingResult> DescribeAndStoreAsync(
        AppModuleSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = await store.GetAsync(source.Key, source.Version, cancellationToken).ConfigureAwait(false);
        switch (existing)
        {
            case StoredAppDescription:
                return new HostingSuccess();
            case HostingError { Status: 404 }:
                break;
            case HostingError error:
                return error;
        }

        var runResult = await InvokeAsync(source, cancellationToken).ConfigureAwait(false);
        return runResult switch
        {
            AppDescribedManifest described when described.IsEmpty => new HostingSuccess(),
            AppDescribedManifest described => await store.SaveAsync(source.Key, source.Version, described, cancellationToken).ConfigureAwait(false) switch
            {
                StoredAppDescription => new HostingSuccess(),
                HostingError error => error,
            },
            HostingError error => error,
        };
    }

    public async ValueTask<DescribeManifestRunResult> InvokeAsync(
        AppModuleSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var now = time.GetUtcNow();
        var timeoutMs = Math.Clamp(source.Manifest.Limits.TimeoutMs, 1, DescribeManifestLimits.MaxTimeoutMs);
        var invocation = new AppInvocation(
            source.Key,
            source.Version,
            source.Manifest,
            AppTrigger.Describe,
            user: null,
            tenant: null,
            deadline: now + TimeSpan.FromMilliseconds(timeoutMs));

        var call = new AppCall(DescribeManifestLimits.ExportName, EmptyMeta);
        var outcome = await executor.InvokeAsync(invocation, source, call, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppCallOutput output => DescribeManifestValidator.Validate(output.Meta, output.Body, source.Manifest) switch
            {
                AppDescribedManifest described => described,
                HostingError error => error,
            },
            HostingError { Code: "app_missing_export" } => AppDescribedManifest.Empty,
            HostingError { Code: "app_timeout" } => new HostingError(
                StatusCodes.Status504GatewayTimeout,
                "app_timeout",
                "describe_manifest did not finish before the deadline."),
            HostingError { Status: >= 500 } error => new HostingError(
                StatusCodes.Status502BadGateway,
                "app_describe_failed",
                $"describe_manifest failed: {error.Message}"),
            HostingError error => error,
        };
    }
}
