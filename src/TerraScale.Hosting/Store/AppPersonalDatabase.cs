namespace TerraScale.Hosting;

public sealed record AppDatabaseLocation(string Id, string EngineKey);
public readonly union AppLocationResult(AppDatabaseLocation, HostingError);
public delegate ValueTask<AppLocationResult> ResolveAppDatabase(AppKey key, string name, CancellationToken ct);
public delegate ValueTask<HostingResult> CheckPersonalAppDatabase(AppKey key, CancellationToken ct);
public delegate ValueTask<AppLocationResult> ResolvePersonalAppDatabase(AppKey key, string userId, bool write, CancellationToken ct);

public static class AppPersonalDatabase
{
    public const string Selector = "@personal";

    public static readonly HostingError SignInRequired = new(401, "sign_in_required", "Sign in to use your personal data.");

    public static bool IsSelector(string? name) => string.Equals(name, Selector, StringComparison.Ordinal);

    public static bool IsBinding(AppDatabase database) =>
        IsSelector(database.Name) && IsSelector(database.Id);

    public static bool IsAvailable(AppDatabase? database, string userId) =>
        database is not null && (!IsSelector(database.Name) || AppUrlRules.IsId(userId));

    internal static string LocalKey(AppKey key, string userId) => $"local_{key.Id}_personal_{userId}";
}
