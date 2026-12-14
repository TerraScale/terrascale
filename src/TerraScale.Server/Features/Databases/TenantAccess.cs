using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct OrdinaryDatabaseBinding;

public readonly record struct VerifiedTenantBinding(TenantDatabaseBinding Binding);

public readonly record struct TenantBindingMismatch(string DatabaseName);

public readonly union TenantBindingOutcome(OrdinaryDatabaseBinding, VerifiedTenantBinding, TenantBindingMismatch);

public static class TenantAccess
{
    public static bool IsTenantHandle(string? databaseName) =>
        databaseName is not null && DatabaseDirectoryQueryParser.IsCanonicalHandle(databaseName);

    public static TenantBindingOutcome Verify(string projectId, DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (database.Tenant is not { } binding)
        {
            return new OrdinaryDatabaseBinding();
        }

        return MatchesCanonicalHandle(projectId, database, binding)
            ? new VerifiedTenantBinding(binding)
            : new TenantBindingMismatch(database.Name);
    }

    private static bool MatchesCanonicalHandle(string projectId, DatabaseInfo database, TenantDatabaseBinding binding)
    {
        if (projectId is not { Length: > 0 }
            || binding.TenantId is not { Length: > 0 }
            || !string.Equals(database.ProjectId, projectId, StringComparison.Ordinal)
            || !IsTenantHandle(database.Name))
        {
            return false;
        }

        var spec = new TenantDatabaseSpec(binding.Name, binding.Environment, binding.Service, binding.Template, binding.Version);
        var databaseId = TenantIdentity.DatabaseId(projectId, binding.TenantId, spec);
        return string.Equals(database.Id, databaseId, StringComparison.Ordinal)
            && string.Equals(database.Name, TenantIdentity.DatabaseName(databaseId), StringComparison.Ordinal);
    }
}
