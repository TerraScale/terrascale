using System.Reflection;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace TerraScale.Endpoints;

internal static class OpenApiInclusion
{
    private const string DashboardTag = "Dashboard";
    private const string DashboardNamespace = "TerraScale.Dashboard";

    private static readonly string[] ReservedPrefixes =
    [
        "app",
        "login",
        "register",
        "logout",
        "forgot-password",
        "reset-password",
        "verify-email",
        "docs",
        "terms",
        "privacy",
        "security",
        "internal",
        "openapi",
        "openapi.json",
        "api/docs",
        "billing/webhook",
        "oauth/authorize",
        "oauth/consent",
        "auth/social",
    ];

    internal static bool Allows(ApiDescription description, EndpointOptions options)
    {
        var metadata = description.ActionDescriptor.EndpointMetadata;
        return !metadata.OfType<IExcludeFromDescriptionMetadata>().Any(static item => item.ExcludeFromDescription)
            && !metadata.OfType<ITagsMetadata>().Any(static item => item.Tags.Any(static tag => string.Equals(tag, DashboardTag, StringComparison.OrdinalIgnoreCase)))
            && !metadata.OfType<EndpointIdentityMetadata>().Any(static identity => IsDashboard(identity.EndpointType))
            && !metadata.OfType<MethodInfo>().Any(static method => IsDashboard(method.DeclaringType))
            && !IsReserved(Normalize(description.RelativePath), options)
            && (options.ShouldIncludeInOpenApi?.Invoke(description) ?? true);
    }

    internal static string Normalize(string? relativePath) => (relativePath ?? string.Empty).Trim().Trim('/');

    private static bool IsDashboard(Type? type) =>
        type is not null
        && (StartsWithDashboard(type.Namespace) || StartsWithDashboard(type.Assembly.GetName().Name));

    private static bool StartsWithDashboard(string? name) =>
        name is not null && name.StartsWith(DashboardNamespace, StringComparison.Ordinal);

    private static bool IsReserved(string path, EndpointOptions options) =>
        path.Length == 0
        || ReservedPrefixes.Any(prefix => UnderPrefix(path, prefix))
        || UnderPrefix(path, Normalize(options.ScalarRoute))
        || (options.OpenApiAliasRoute is { } alias && UnderPrefix(path, Normalize(alias)));

    private static bool UnderPrefix(string path, string prefix) =>
        prefix.Length > 0
        && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (path.Length == prefix.Length || path[prefix.Length] == '/');
}
