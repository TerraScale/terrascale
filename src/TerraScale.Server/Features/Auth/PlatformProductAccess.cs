using TerraScale.Functions.Hosting;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

internal readonly record struct ProductGrants(bool Apps, bool Containers, bool Registry, bool Functions = false)
{
    internal bool Allows(string key) => key switch
    {
        PlatformFeatures.Apps => Apps,
        PlatformFeatures.Containers => Containers,
        PlatformFeatures.Registry => Registry,
        PlatformFeatures.Functions => Functions,
        _ => false,
    };
}

internal readonly union ProductGrantsOutcome(ProductGrants, SystemStorageError);

public sealed class PlatformProductAccess(FeatureGateStore features, SystemStore store, FunctionsSettings functions) : IDashboardProducts
{
    public async ValueTask<DashboardProducts> ResolveAsync(string userId, CancellationToken cancellationToken)
    {
        if (await store.IsVerifiedPlatformOwnerAsync(userId, cancellationToken))
        {
            return new DashboardProducts(true, true, true, functions.Enabled);
        }

        return await MemberGrantsAsync(userId, cancellationToken) switch
        {
            ProductGrants grants => new DashboardProducts(grants.Apps, grants.Containers, false, grants.Functions),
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
            ? new ProductGrants(true, true, true, functions.Enabled)
            : await MemberGrantsAsync(userId, cancellationToken);

    private async ValueTask<ProductGrantsOutcome> MemberGrantsAsync(string userId, CancellationToken cancellationToken)
    {
        var products = await features.ProductsAsync(userId, cancellationToken);
        if (products is not ProductGrants grants || !functions.Enabled)
        {
            return products;
        }

        return await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, userId, cancellationToken) switch
        {
            PlatformFeatureEnabled => grants with { Functions = true },
            PlatformFeatureDisabled => grants,
            SystemStorageError error => error,
        };
    }
}
