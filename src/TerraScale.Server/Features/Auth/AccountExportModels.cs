using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Auth;

public sealed record AccountExport(
    DateTimeOffset ExportedAt,
    AccountExportProfile Account,
    IReadOnlyList<AccountExportSession> Sessions,
    IReadOnlyList<AccountExportOAuthClient> OAuthClients,
    IReadOnlyList<AccountExportProject> Projects,
    AccountExportSubscription? Subscription,
    AccountUsageResponse? Usage,
    IReadOnlyList<AccountExportMembership> Memberships,
    IReadOnlyList<AccountExportSocialAccount> SocialAccounts,
    IReadOnlyList<AccountExportPasskey> Passkeys);

public sealed record AccountExportSocialAccount(string Provider, string Email, DateTimeOffset CreatedAt);

public sealed record AccountExportPasskey(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record AccountExportMembership(string ProjectId, string ProjectName, string Role, DateTimeOffset JoinedAt);

public sealed record AccountExportProfile(
    string Id,
    string Email,
    string Name,
    DateTimeOffset CreatedAt,
    bool EmailVerified,
    bool MfaEnabled);

public sealed record AccountExportSession(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string? Browser, string? System, string? Country);

public sealed record AccountExportOAuthClient(
    string Id,
    string ProjectId,
    string ClientId,
    string Name,
    IReadOnlyList<string> RedirectUris,
    string Scopes,
    bool IsPublic,
    DateTimeOffset CreatedAt);

public sealed record AccountExportProject(
    string Id,
    string Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<AccountExportApiKey> ApiKeys,
    IReadOnlyList<AccountExportDatabase> Databases,
    IReadOnlyList<AccountExportBucket> Buckets,
    IReadOnlyList<AccountExportWebhook> Webhooks);

public sealed record AccountExportApiKey(
    string Id,
    string Name,
    string Prefix,
    IReadOnlyList<string>? Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt);

public sealed record AccountExportDatabase(string Id, string Name, DateTimeOffset CreatedAt);

public sealed record AccountExportBucket(string Id, string Name, DateTimeOffset CreatedAt)
{
    public string? TenantId { get; init; }
}

public sealed record AccountExportWebhook(
    string Id,
    string Url,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AccountExportSubscription(
    string PlanSlug,
    string PlanName,
    string Status,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd);
