using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;

namespace TerraScale.Server.Features.Projects.Transfers;

public static class ProjectAuthorityKinds
{
    public const string CreateProject = "project_create";
    public const string RenameProject = "project_rename";
    public const string DeleteProject = "project_delete";
    public const string CreateTransfer = "transfer_create";
    public const string AdminTransfer = "transfer_admin";
    public const string AcceptTransfer = "transfer_accept";
    public const string DeclineTransfer = "transfer_decline";
    public const string CancelTransfer = "transfer_cancel";
    public const string AdminCancelTransfer = "transfer_admin_cancel";
    public const string CancelByToken = "transfer_cancel_token";
    public const string BlockByToken = "transfer_block_token";
    public const string UnblockEmail = "transfer_unblock";
    public const string CloseAccount = "account_close";
}

public sealed record ProjectAuthorityCommand(
    string Kind,
    string AuthorityNode,
    string ActorUserId,
    string ActorEmail,
    string? ProjectId = null,
    string? TransferId = null,
    bool SecondFactor = false,
    JsonElement? Payload = null);

public sealed record ProjectAuthorityReply(int Status, string? Code = null, string? Message = null, bool Retryable = false, JsonElement? Body = null);

public sealed record ProjectAuthorityNodeReply(string? Authority, string Capability, string Node);

public sealed record FenceRequest(string TransferId, long Version, bool Confirm);

public sealed record FenceReply(bool Holds, bool Fencing, string Capability, long LocalVersion, string? LocalState, bool CancelSaved = false);

public sealed record FenceAcks(string? Missing, bool CancelSaved);

public sealed record ProjectAuthorityCapability(string Value)
{
    public const string Variable = "TS_PROJECT_AUTHORITY_CAPABILITY";
    public const string Current = "ownership-fence/1";
    public const string Absent = "absent";

    public bool Supported => string.Equals(Value, Current, StringComparison.Ordinal);

    public static ProjectAuthorityCapability FromEnvironment() =>
        new(Environment.GetEnvironmentVariable(Variable)?.Trim() is { Length: > 0 } value ? value : Current);
}

public readonly record struct ProjectAuthorityLocal;

public readonly record struct ProjectAuthorityRemote(PeerDescriptor Peer);

public readonly record struct ProjectAuthorityUnavailable(string Code, string Message, bool Retryable);

public readonly union ProjectAuthorityRoute(ProjectAuthorityLocal, ProjectAuthorityRemote, ProjectAuthorityUnavailable);

public sealed partial class ProjectAuthority(
    TenantAuthority tenancy,
    TenantAuthorityConfig config,
    PeerDiscovery discovery,
    ProjectAuthorityCapability capability,
    TimeProvider time,
    ILogger<ProjectAuthority> logger)
{
    public const string UnavailableCode = "transfer_authority_unavailable";
    public const string DisagreementCode = "project_authority_disagreement";
    public const string SyncingCode = "project_authority_syncing";
    public const string NodesNotReadyCode = "transfer_nodes_not_ready";

    public static readonly TimeSpan AgreementLifetime = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (ProjectAuthorityNodeReply? Reply, long At)> _named = new(StringComparer.Ordinal);

    public string LocalNode => tenancy.LocalNode;

    public string? Node => config.Node;

    public ProjectAuthorityCapability Capability => capability;

    public bool IsClustered => discovery.IsConfigured || discovery.GetPeers().Count > 0;

    public IReadOnlyList<PeerDescriptor> Peers => discovery.GetPeers();

    public bool IsReachable(PeerDescriptor peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return discovery.IsReachable(peer.Node);
    }

    public ProjectAuthorityRoute Resolve() =>
        tenancy.Resolve() switch
        {
            TenantAuthorityLocal => new ProjectAuthorityLocal(),
            TenantAuthorityRemote remote => new ProjectAuthorityRemote(remote.Peer),
            TenancyAuthorityUnavailable unavailable => new ProjectAuthorityUnavailable(UnavailableCode, Retry(unavailable.Retryable), unavailable.Retryable),
        };

    public bool IsLocalAuthority => Resolve() is ProjectAuthorityLocal;

    public bool Accepts(string authorityNode) =>
        !IsClustered ? string.Equals(authorityNode, LocalNode, StringComparison.Ordinal) : tenancy.Accepts(authorityNode);

    public string AuthorityNodeName => config.Node ?? LocalNode;

    public async ValueTask<ProjectAuthorityUnavailable?> GuardAsync(ProjectAuthorityClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!IsClustered)
        {
            return null;
        }

        if (!discovery.HasFinishedSystemSyncWithEveryPeer())
        {
            LogNotSynced(logger);
            return new ProjectAuthorityUnavailable(SyncingCode, Retry(true), true);
        }

        foreach (var peer in discovery.GetPeers())
        {
            if (!discovery.IsReachable(peer.Node))
            {
                continue;
            }

            if (await NamedByAsync(client, peer, cancellationToken) is { } named
                && named.Capability != ProjectAuthorityCapability.Absent
                && !string.Equals(named.Authority, config.Node, StringComparison.Ordinal))
            {
                LogDisagreement(logger, peer.Node, named.Authority ?? "none", config.Node ?? "none", TenantAuthorityConfig.NodeVariable);
                return new ProjectAuthorityUnavailable(
                    DisagreementCode,
                    "Project changes are paused while the servers disagree on which one decides. Retry the same request in a few seconds.",
                    true);
            }
        }

        return null;
    }

    public async ValueTask<ProjectAuthorityUnavailable?> AllNodesCapableAsync(ProjectAuthorityClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!capability.Supported)
        {
            return NodesNotReady(LocalNode);
        }

        foreach (var peer in discovery.GetPeers())
        {
            var named = await client.AuthorityOfAsync(peer, cancellationToken);
            if (named is not { Capability: ProjectAuthorityCapability.Current })
            {
                LogNotCapable(logger, peer.Node, named?.Capability ?? "unreachable");
                return NodesNotReady(peer.Node);
            }
        }

        return null;
    }

    private static ProjectAuthorityUnavailable NodesNotReady(string node) =>
        new(NodesNotReadyCode, $"Some servers are being updated ({node}). Try again in a few minutes; nothing was changed.", true);

    public async ValueTask<bool> RunsOldBuildAsync(ProjectAuthorityClient client, PeerDescriptor peer, CancellationToken cancellationToken) =>
        await NamedByAsync(client, peer, cancellationToken) is { Capability: ProjectAuthorityCapability.Absent };

    private async ValueTask<ProjectAuthorityNodeReply?> NamedByAsync(ProjectAuthorityClient client, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_named.TryGetValue(peer.Node, out var cached) && time.GetElapsedTime(cached.At) < AgreementLifetime)
            {
                return cached.Reply;
            }
        }

        var asked = await client.AuthorityOfAsync(peer, cancellationToken);
        if (asked is not null)
        {
            lock (_gate)
            {
                _named[peer.Node] = (asked, time.GetTimestamp());
            }
        }

        return asked;
    }

    private static string Retry(bool retryable) =>
        retryable
            ? "The server that decides project ownership is briefly unavailable. Retry the same request in a few seconds; nothing was changed."
            : "Project ownership changes are not available in this deployment yet. Contact support if this persists.";

    [LoggerMessage(EventId = 8301, Level = LogLevel.Warning, Message = "Project authority commands wait until this node has synced the system database with every listed peer")]
    private static partial void LogNotSynced(ILogger logger);

    [LoggerMessage(EventId = 8302, Level = LogLevel.Warning, Message = "Peer {Peer} names {PeerAuthority} as authority while this node names {LocalAuthority}; project commands are paused until {Variable} matches on every peer")]
    private static partial void LogDisagreement(ILogger logger, string peer, string peerAuthority, string localAuthority, string variable);

    [LoggerMessage(EventId = 8303, Level = LogLevel.Warning, Message = "Peer {Peer} does not support the ownership fence (capability {Capability}); transfers wait until every node runs a build that does")]
    private static partial void LogNotCapable(ILogger logger, string peer, string capability);
}
