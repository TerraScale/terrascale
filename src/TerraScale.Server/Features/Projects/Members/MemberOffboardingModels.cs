using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed record MemberCreatedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record MemberRevokedCredentials(int ApiKeys, int Webhooks, int OAuthClients)
{
    public static MemberRevokedCredentials Of(IReadOnlyList<MemberCredentialEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new(
            entries.Count(static entry => entry.Kind == MemberCredentialKinds.ApiKey),
            entries.Count(static entry => entry.Kind == MemberCredentialKinds.Webhook),
            entries.Count(static entry => entry.Kind == MemberCredentialKinds.OAuthClient));
    }
}

public sealed record MemberCredentialEntry(string Kind, string Id, string Name);

public static class MemberCredentialKinds
{
    public const string ApiKey = "api_key";
    public const string Webhook = "webhook";
    public const string OAuthClient = "oauth_client";
    public const string Invite = "invite";
}

public sealed record RemovedProjectMemberResponse(
    bool Removed,
    string UserId,
    MemberCreatedCredentials CreatedCredentials,
    MemberRevokedCredentials RevokedCredentials,
    IReadOnlyList<MemberCredentialEntry> Revoked,
    IReadOnlyList<MemberCredentialEntry> Kept);

public sealed record MemberCredentials(
    IReadOnlyList<ApiKeyInfo> ApiKeys,
    IReadOnlyList<WebhookRecord> Webhooks,
    IReadOnlyList<OAuthClientInfo> OAuthClients,
    IReadOnlyList<ProjectInviteInfo> PendingInvites)
{
    public static readonly MemberCredentials None = new([], [], [], []);

    public MemberCreatedCredentials Counts => new(ApiKeys.Count, Webhooks.Count, OAuthClients.Count);

    public bool IsEmpty => ApiKeys.Count == 0 && Webhooks.Count == 0 && OAuthClients.Count == 0 && PendingInvites.Count == 0;

    public IReadOnlyList<MemberCredentialEntry> Entries =>
    [
        .. ApiKeys.Select(static key => Entry(key)),
        .. Webhooks.Select(static hook => Entry(hook)),
        .. OAuthClients.Select(static client => Entry(client)),
        .. PendingInvites.Select(static invite => Entry(invite)),
    ];

    public IReadOnlyDictionary<string, CredentialAuthor> Authors { get; init; } = new Dictionary<string, CredentialAuthor>(StringComparer.Ordinal);

    public MemberCredentials Only(Func<string, bool> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        return new(
            [.. ApiKeys.Where(key => include(key.Id))],
            [.. Webhooks.Where(hook => include(hook.Id))],
            [.. OAuthClients.Where(client => include(client.Id))],
            [.. PendingInvites.Where(invite => include(invite.Id))]);
    }

    public MemberCredentialSplit Split(IReadOnlySet<string> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var known = new HashSet<string>(StringComparer.Ordinal);
        known.UnionWith(ApiKeys.Select(static key => key.Id));
        known.UnionWith(Webhooks.Select(static hook => hook.Id));
        known.UnionWith(OAuthClients.Select(static client => client.ClientId));
        return new MemberCredentialSplit(
            new MemberCredentials(
                [.. ApiKeys.Where(key => !keep.Contains(key.Id))],
                [.. Webhooks.Where(hook => !keep.Contains(hook.Id))],
                [.. OAuthClients.Where(client => !keep.Contains(client.ClientId))],
                PendingInvites),
            new MemberCredentials(
                [.. ApiKeys.Where(key => keep.Contains(key.Id))],
                [.. Webhooks.Where(hook => keep.Contains(hook.Id))],
                [.. OAuthClients.Where(client => keep.Contains(client.ClientId))],
                []),
            [.. keep.Where(id => !known.Contains(id)).Order(StringComparer.Ordinal)]);
    }

    public static MemberCredentialEntry Entry(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(MemberCredentialKinds.ApiKey, key.Id, key.Name);
    }

    public static MemberCredentialEntry Entry(WebhookRecord hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        return new(MemberCredentialKinds.Webhook, hook.Id, hook.Description ?? string.Empty);
    }

    public static MemberCredentialEntry Entry(OAuthClientInfo client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new(MemberCredentialKinds.OAuthClient, client.ClientId, client.Name);
    }

    public static MemberCredentialEntry Entry(ProjectInviteInfo invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        return new(MemberCredentialKinds.Invite, invite.Id, invite.Email);
    }
}

public sealed record MemberCredentialSplit(MemberCredentials Revoke, MemberCredentials Keep, IReadOnlyList<string> Unknown);

public sealed record MemberOffboardingApplied(IReadOnlyList<MemberCredentialEntry> Revoked);

public readonly record struct OffboardingDeferred(int Operations);

public readonly union MemberCredentialsOutcome(MemberCredentials, SystemStorageError);

public readonly union MemberCommitOutcome(MemberOffboardingApplied, OffboardingDeferred, SystemStorageError);

public readonly union MemberRevocationOutcome(MemberOffboardingApplied, SystemStorageError);
