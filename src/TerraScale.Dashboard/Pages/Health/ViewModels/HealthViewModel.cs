using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Health.ViewModels;

public sealed class HealthViewModel(DashboardOptions options, TimeProvider timeProvider)
{
    public async ValueTask<HealthTabModel> LoadAsync(TerraScaleClient sdk, DiscoveryResponse? knownDocument, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var discovery = sdk.Discovery;
        var healthTask = discovery.GetHealthAsync(cancellationToken);
        var readinessTask = discovery.GetReadinessAsync(cancellationToken);
        var documentTask = knownDocument is null ? discovery.GetDiscoveryAsync(cancellationToken) : null;
        var regionsTask = discovery.ListRegionsAsync(cancellationToken);
        await Task.WhenAll(healthTask, readinessTask, documentTask ?? Task.CompletedTask, regionsTask);
        var (health, healthError) = HealthOf(await healthTask);
        var (readiness, readinessError) = ReadinessOf(await readinessTask);
        var (document, documentError) = documentTask is null ? (knownDocument, null) : DiscoveryOf(await documentTask);
        var (regions, regionsError) = RegionsOf(await regionsTask);
        return new HealthTabModel(
            options,
            health,
            healthError,
            readiness,
            readinessError,
            document,
            documentError,
            regions.Count > 0 ? regions : document?.Regions ?? [],
            regionsError,
            ConsoleActions.LiveLabel(null, timeProvider.GetUtcNow()));
    }

    private static (HealthResponse? Health, DashboardError? Error) HealthOf(GetHealthOutcome outcome) => outcome switch
    {
        HealthResponse health => (health, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (HealthResponse? Health, DashboardError? Error) ReadinessOf(GetReadinessOutcome outcome) => outcome switch
    {
        HealthResponse health => (health, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (DiscoveryResponse? Discovery, DashboardError? Error) DiscoveryOf(GetDiscoveryOutcome outcome) => outcome switch
    {
        DiscoveryResponse discovery => (discovery, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<RegionPeer> Regions, DashboardError? Error) RegionsOf(ListRegionsOutcome outcome) => outcome switch
    {
        IReadOnlyList<RegionPeer> regions => (regions, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
