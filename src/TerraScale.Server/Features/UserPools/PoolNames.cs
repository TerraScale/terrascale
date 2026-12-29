using TerraScale.Engine;

namespace TerraScale.Server.Features.UserPools;

public static class PoolNames
{
    public const string DatabasePrefix = "ts_user_pool_";
    public const string Kind = "user_pool";
    public const int MaxLength = 40;

    public static bool IsValid(string? pool) => pool is { Length: >= 1 and <= MaxLength } && Identifiers.IsValidName(pool);

    public static string Database(string pool) => DatabasePrefix + pool;

    public static string Pool(string database) => database[DatabasePrefix.Length..];

    public static bool IsPoolDatabase(string? database) =>
        database is not null && database.StartsWith(DatabasePrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsPoolKey(string databaseKey)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        return Infrastructure.SystemStore.DatabaseNameOf(databaseKey).StartsWith(DatabasePrefix, StringComparison.OrdinalIgnoreCase);
    }
}
