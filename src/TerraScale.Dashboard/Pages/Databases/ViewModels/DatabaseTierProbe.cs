namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public readonly record struct DatabaseBrowsable(DatabaseStorageStatus? Storage);

public readonly record struct DatabaseCold(DatabaseStorageStatus Storage);

public readonly record struct DatabaseTierUnknown(DashboardError Error);

public readonly union DatabaseTierProbe(DatabaseBrowsable, DatabaseCold, DatabaseTierUnknown);

public static class DatabaseTiers
{
    public const string UnknownTierMessage =
        "Collections stay hidden until the storage tier is known, so viewing a database never loads it from cold storage. Refresh to try again.";

    public static DashboardError Hidden(DashboardError cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
        return cause with { Title = "Collections hidden", Message = UnknownTierMessage };
    }

    public static DashboardError Unknown(DashboardError cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
        return cause with { Title = "Storage tier unknown", Message = $"{cause.Message} {UnknownTierMessage}" };
    }

    public static async Task<DatabaseTierProbe> ProbeAsync(DatabaseClient database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        return await database.GetStorageAsync(cancellationToken) switch
        {
            DatabaseStorageStatus status when string.Equals(status.Tier, StorageTiers.Cold, StringComparison.Ordinal) => new DatabaseCold(status),
            DatabaseStorageStatus status => new DatabaseBrowsable(status),
            ApiFailure failure => FromFailure(failure),
        };
    }

    private static DatabaseTierProbe FromFailure(ApiFailure failure)
    {
        var error = DashboardErrorMapper.Map(failure);
        return string.Equals(error.Code, ApiErrorCodes.FeatureUnavailable, StringComparison.Ordinal)
            ? new DatabaseBrowsable(null)
            : new DatabaseTierUnknown(error);
    }
}
