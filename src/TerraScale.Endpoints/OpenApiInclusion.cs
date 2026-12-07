using System.Reflection;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace TerraScale.Endpoints;

internal static class OpenApiInclusion
{
    private static readonly string[] UiTags =
    [
        "Dashboard",
        "Docs",
        "Landing",
    ];

    private static readonly string[] UiNamespaces =
    [
        "TerraScale.Ui",
        "TerraScale.Dashboard",
        "TerraScale.Docs",
        "TerraScale.Landing",
    ];

    private static readonly string[] ReservedPrefixes =
    [
        "_",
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
            && !metadata.OfType<ITagsMetadata>().Any(static item => item.Tags.Any(IsUiTag))
            && !metadata.OfType<EndpointIdentityMetadata>().Any(static identity => IsUiType(identity.EndpointType))
            && !metadata.OfType<MethodInfo>().Any(static method => IsUiType(method.DeclaringType))
            && !IsReserved(Normalize(description.RelativePath), options)
            && (options.ShouldIncludeInOpenApi?.Invoke(description) ?? true);
    }

    internal static string Normalize(string? relativePath) => (relativePath ?? string.Empty).Trim().Trim('/');

    private static bool IsUiTag(string tag) =>
        UiTags.Any(uiTag => string.Equals(tag, uiTag, StringComparison.OrdinalIgnoreCase));

    private static bool IsUiType(Type? type) =>
        type is not null
        && (IsUiNamespace(type.Namespace) || IsUiNamespace(type.Assembly.GetName().Name));

    private static bool IsUiNamespace(string? name) =>
        name is not null && UiNamespaces.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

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
