namespace TerraScale.Ui.Runtime;

public sealed record ServiceStatus(bool Available, DateTimeOffset CheckedAt, bool Limited = false)
{
    private static readonly TerraScaleRequestOptions SingleAttempt = new() { MaxAttempts = 1 };

    public string Label => Limited ? "Limited availability" : Available ? "Operational" : "Status unavailable";

    public string Tone => Available && !Limited ? DashboardTones.Ok : DashboardTones.Warn;

    public static async Task<ServiceStatus> CheckAsync(TerraScaleClient client, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        using var probe = client.WithRequestOptions(SingleAttempt);
        return await probe.Discovery.GetReadinessAsync(cancellationToken) switch
        {
            HealthResponse response => new ServiceStatus(string.Equals(response.Status, "ready", StringComparison.OrdinalIgnoreCase), clock.GetUtcNow(), response.Limited),
            ApiFailure => new ServiceStatus(false, clock.GetUtcNow()),
        };
    }
}
