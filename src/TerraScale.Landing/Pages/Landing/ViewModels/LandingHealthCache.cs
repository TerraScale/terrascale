using TerraScale.Landing.Pages.Landing.Models;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public sealed class LandingHealthCache(DashboardSdkFactory sdk, DashboardOptions options, TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    private readonly Lock gate = new();
    private LandingHealth? snapshot;

    public async ValueTask<LandingHealth> GetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = timeProvider.GetUtcNow();
        lock (gate)
        {
            if (snapshot is { } cached && now - cached.CheckedAt < Lifetime)
            {
                return cached;
            }
        }

        var discovered = await sdk.Anonymous(context).Discovery.GetDiscoveryAsync(cancellationToken);
        var fresh = LandingHealth.From(discovered, options, timeProvider.GetUtcNow());
        lock (gate)
        {
            if (snapshot is not { } current || current.CheckedAt < fresh.CheckedAt)
            {
                snapshot = fresh;
            }

            return snapshot;
        }
    }
}
