using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

internal readonly record struct ProductGrants(bool Apps, bool Containers, bool Registry)
{
    internal bool Allows(string key) => key switch
    {
        PlatformFeatures.Apps => Apps,
        PlatformFeatures.Containers => Containers,
        PlatformFeatures.Registry => Registry,
        _ => false,
    };
}

internal readonly union ProductGrantsOutcome(ProductGrants, SystemStorageError);

public sealed class PlatformProductAccess(FeatureGateStore features, SystemStore store) : IDashboardProducts
{
    public async ValueTask<DashboardProducts> ResolveAsync(string userId, CancellationToken cancellationToken)
    {
        if (await store.IsVerifiedPlatformOwnerAsync(userId, cancellationToken))
        {
            return new DashboardProducts(true, true, true);
        }

        return await features.ProductsAsync(userId, cancellationToken) switch
        {
            ProductGrants grants => new DashboardProducts(grants.Apps, grants.Containers, false),
            SystemStorageError => default,
        };
    }

    public async ValueTask<PlatformFeatureOutcome> CheckProjectAsync(string projectId, string key, CancellationToken cancellationToken) =>
        await store.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => await CheckAsync(project.OwnerId, key, cancellationToken),
            SystemNotFound => new PlatformFeatureDisabled(),
            SystemStorageError error => error,
        };

    internal async ValueTask<PlatformFeatureOutcome> CheckAsync(string userId, string key, CancellationToken cancellationToken) =>
        await GrantsAsync(userId, cancellationToken) switch
        {
            ProductGrants grants when grants.Allows(key) => new PlatformFeatureEnabled(),
            ProductGrants => new PlatformFeatureDisabled(),
            SystemStorageError error => error,
        };

    internal async ValueTask<ProductGrantsOutcome> GrantsAsync(string userId, CancellationToken cancellationToken) =>
        await store.IsVerifiedPlatformOwnerAsync(userId, cancellationToken)
            ? new ProductGrants(true, true, true)
            : await features.ProductsAsync(userId, cancellationToken);
}
