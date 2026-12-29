using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public delegate ValueTask<AppReleaseLookupResult> AppReleaseSelect(
    AppKey key,
    string? previewVersion,
    string visitor,
    AppTenant? tenant,
    CancellationToken cancellationToken);

public sealed record AppRegistryEntry(
    string App,
    string Mount,
    string Version,
    string Url,
    IReadOnlyList<AppMenuEntry> Menu,
    IReadOnlyList<AppPermissionEntry> Permissions,
    IReadOnlyList<AppToolEntry> Tools,
    bool Untrusted = true);

public sealed record AppRegistryList(
    string ProjectId,
    AppTenant? Tenant,
    IReadOnlyList<AppRegistryEntry> Apps);

public sealed record AppRegistryTenantView(
    string Id,
    string ExternalId,
    string? Slug);

public sealed record AppRegistryResponse(
    string ProjectId,
    AppRegistryTenantView? Tenant,
    string PermissionsNote,
    string TrustNote,
    bool Untrusted,
    IReadOnlyList<AppRegistryEntry> Apps);

public sealed record AppRegistryHostEntry(
    string App,
    string Mount,
    string Version,
    IReadOnlyList<AppMenuEntry> Menu,
    IReadOnlyList<AppPermissionEntry> Permissions,
    IReadOnlyList<AppToolEntry> Tools,
    bool Untrusted = true);

public sealed record AppRegistryHostPayload(
    IReadOnlyList<AppRegistryHostEntry> Apps,
    bool Untrusted,
    string PermissionsNote,
    string TrustNote);

public readonly union AppRegistryResult(AppRegistryList, HostingError);
