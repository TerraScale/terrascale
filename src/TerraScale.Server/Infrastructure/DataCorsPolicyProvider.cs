using Microsoft.AspNetCore.Cors.Infrastructure;

namespace TerraScale.Server.Infrastructure;

internal sealed class DataCorsPolicyProvider(ServerConfig config) : ICorsPolicyProvider
{
    private static readonly TimeSpan PreflightAge = TimeSpan.FromHours(2);

    private readonly CorsPolicy open = Headers(new CorsPolicyBuilder().AllowAnyOrigin()).Build();

    private readonly CorsPolicy? configured = config.AllowedOrigins.Count == 0
        ? null
        : Headers(new CorsPolicyBuilder().WithOrigins([.. config.AllowedOrigins])).Build();

    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(IsDatabaseRoute(context.Request.Path.Value) ? open : configured);
    }

    internal static bool IsDatabaseRoute(string? path)
    {
        var rest = path.AsSpan();
        if (rest.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest["/projects/".Length..];
            var end = rest.IndexOf('/');
            if (end <= 0)
            {
                return false;
            }

            rest = rest[end..];
        }

        if (!rest.StartsWith("/databases/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        rest = rest["/databases/".Length..];
        var name = rest.IndexOf('/');
        return name > 0
            && !rest[name..].Equals("/backups", StringComparison.OrdinalIgnoreCase)
            && !rest[name..].StartsWith("/backups/", StringComparison.OrdinalIgnoreCase);
    }

    private static CorsPolicyBuilder Headers(CorsPolicyBuilder policy) => policy
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders(HttpHardeningMiddleware.ExposedHeaders)
        .SetPreflightMaxAge(PreflightAge);
}
