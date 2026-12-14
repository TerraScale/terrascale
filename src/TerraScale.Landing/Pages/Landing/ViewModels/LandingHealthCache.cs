using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public sealed class LandingHealthCache(DashboardSdkFactory sdk, TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    private readonly Lock gate = new();
    private ServiceStatus? snapshot;

    public async ValueTask<ServiceStatus> GetAsync(HttpContext context, CancellationToken cancellationToken)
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

        var fresh = await ServiceStatus.CheckAsync(sdk.Anonymous(context), timeProvider, cancellationToken);
        if (!fresh.Available)
        {
            return fresh;
        }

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
