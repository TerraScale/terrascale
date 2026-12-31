using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed record AppPreviewResolution(AppKey Key, string ShortVersion);

public sealed class AppReleaseSelector(AppRolloutCache cache, AppOrigins origins, TimeProvider time, Abuse.AppSuspensionStore suspensions, IServiceProvider services) : IAppReleaseSelector
{
    public async ValueTask<AppReleaseLookupResult> SelectAsync(
        AppKey key,
        string? previewVersion,
        string visitor,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        var state = await suspensions.CheckAppAsync(key, cancellationToken).ConfigureAwait(false);
        if (state is Abuse.AppIsSuspended)
        {
            return new HostingError(403, Abuse.AppSuspensionErrorCodes.AppSuspended, Abuse.AppSuspensionPage.PublicMessage);
        }

        if (state is Abuse.AppSuspensionStorageError)
        {
            return HostingError.Storage();
        }

        _ = await services.GetRequiredService<Abuse.AppAbuseAccounts>().ResolveAsync(key.ProjectId, cancellationToken).ConfigureAwait(false);
        return await cache.SelectAsync(key, previewVersion, visitor, tenant, time, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppPreviewResolution?> ResolvePreviewHostAsync(string host, CancellationToken cancellationToken)
    {
        if (!AppPreviewAddress.TryParse(origins, host, out var parsed))
        {
            return null;
        }

        if (parsed.AppName is { } directName)
        {
            return await cache.HasAppAsync(parsed.ProjectId, directName, cancellationToken)
                ? new AppPreviewResolution(new AppKey(parsed.ProjectId, directName), parsed.ShortVersion) : null;
        }

        if (parsed.NamePrefix is { } prefix && parsed.NameHash is { } hash)
        {
            var key = await cache.ResolveHashedAppAsync(parsed.ProjectId, prefix, hash, cancellationToken).ConfigureAwait(false);
            return key is not null ? new AppPreviewResolution(key, parsed.ShortVersion) : null;
        }

        return null;
    }
}
