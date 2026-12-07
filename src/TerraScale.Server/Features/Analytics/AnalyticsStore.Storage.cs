using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    public async ValueTask<StorageBreakdownOutcome> ComputeStorageAsync(string projectId, CancellationToken cancellationToken)
    {
        var measured = await storageMeter.MeasureAsync([projectId], cancellationToken);
        return measured switch
        {
            IReadOnlyDictionary<string, ProjectStorage> projects when projects.TryGetValue(projectId, out var storage) => ToBreakdown(storage),
            IReadOnlyDictionary<string, ProjectStorage> => new StorageBreakdown(0, 0, 0, 0),
            BillingStorageError failure => new AnalyticsStorageFailure(failure.Message),
        };
    }

    private static StorageBreakdown ToBreakdown(ProjectStorage storage) =>
        new(
            storage.Databases.HotBytes,
            storage.Databases.ColdBytes,
            storage.Files.TotalBytes,
            storage.Databases.HotBytes + storage.Databases.ColdBytes + storage.Files.TotalBytes);
}
