using TerraScale.Server.Features.UserPools;

namespace TerraScale.Server.Infrastructure;

public static class EdgeCacheRules
{
    public static bool NeverCached(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Tenant is not null || PoolNames.IsPoolDatabase(database.Name);
    }
}
