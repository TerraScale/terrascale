using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public sealed class LandingHealthCache(
    IHttpClientFactory httpClientFactory,
    DashboardOptions options,
    TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan PlansLifetime = TimeSpan.FromSeconds(30);

    private readonly Uri apiBaseUri = options.ApiBaseUri;
    private readonly Dictionary<string, string> defaultHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        [DashboardOptions.ConsoleHeader] = options.ConsoleSecret,
    };
    private readonly Lock gate = new();
    private ServiceStatus? snapshot;
    private DateTimeOffset snapshotExpiresAt;
    private Task<ServiceStatus>? healthInFlight;
    private IReadOnlyList<BillingPlan>? plansSnapshot;
    private DateTimeOffset plansExpiresAt;
    private Task<ListBillingPlansOutcome>? plansInFlight;

    public ValueTask<ServiceStatus> GetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = timeProvider.GetUtcNow();
        Task<ServiceStatus> task;
        lock (gate)
        {
            if (snapshot is { } cached && now < snapshotExpiresAt)
            {
                return ValueTask.FromResult(cached);
            }

            healthInFlight ??= RefreshHealthAsync();
            task = healthInFlight;
        }

        return new ValueTask<ServiceStatus>(task.WaitAsync(cancellationToken));
    }

    public ValueTask<ListBillingPlansOutcome> GetPlansAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = timeProvider.GetUtcNow();
        Task<ListBillingPlansOutcome> task;
        lock (gate)
        {
            if (plansSnapshot is { } cached && now < plansExpiresAt)
            {
                return ValueTask.FromResult<ListBillingPlansOutcome>(cached);
            }

            plansInFlight ??= RefreshPlansAsync();
            task = plansInFlight;
        }

        return new ValueTask<ListBillingPlansOutcome>(task.WaitAsync(cancellationToken));
    }

    private TerraScaleClient CreateClient(HttpClient http) => new(new TerraScaleClientOptions
    {
        BaseUrl = apiBaseUri,
        HttpClient = http,
        DefaultHeaders = defaultHeaders,
        TimeProvider = timeProvider,
    });

    private async Task<ServiceStatus> RefreshHealthAsync()
    {
        try
        {
            using var http = httpClientFactory.CreateClient(DashboardSdkFactory.HttpClientName);
            using var client = CreateClient(http);
            var fresh = await ServiceStatus.CheckAsync(client, timeProvider, CancellationToken.None);
            lock (gate)
            {
                var now = timeProvider.GetUtcNow();
                snapshot = fresh;
                snapshotExpiresAt = now + (fresh.Available ? Lifetime : FailureLifetime);
                healthInFlight = null;
                return fresh;
            }
        }
        catch
        {
            lock (gate)
            {
                healthInFlight = null;
            }

            throw;
        }
    }

    private async Task<ListBillingPlansOutcome> RefreshPlansAsync()
    {
        try
        {
            using var http = httpClientFactory.CreateClient(DashboardSdkFactory.HttpClientName);
            using var client = CreateClient(http);
            var outcome = await client.Billing.ListPlansAsync(CancellationToken.None);
            lock (gate)
            {
                if (outcome is IReadOnlyList<BillingPlan> listed)
                {
                    plansSnapshot = listed;
                    plansExpiresAt = timeProvider.GetUtcNow() + PlansLifetime;
                }

                plansInFlight = null;
                return outcome;
            }
        }
        catch
        {
            lock (gate)
            {
                plansInFlight = null;
            }

            throw;
        }
    }
}
