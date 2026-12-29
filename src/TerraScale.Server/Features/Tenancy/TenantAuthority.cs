using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Tenancy;

public sealed record TenantAuthorityConfig(string? Node)
{
    public const string NodeVariable = "TS_TENANCY_AUTHORITY_NODE";

    public static TenantAuthorityConfig FromEnvironment() =>
        new(Environment.GetEnvironmentVariable(NodeVariable)?.Trim() is { Length: > 0 } node ? node : null);
}

public readonly record struct TenantAuthorityLocal;

public readonly record struct TenantAuthorityRemote(PeerDescriptor Peer);

public readonly record struct TenancyAuthorityUnavailable(string Code, string Message, bool Retryable);

public readonly union TenantAuthorityRoute(TenantAuthorityLocal, TenantAuthorityRemote, TenancyAuthorityUnavailable);

public sealed partial class TenantAuthority(
    TenantAuthorityConfig config,
    ReplicationConfig replication,
    PeerDiscovery discovery,
    ILogger<TenantAuthority> logger)
{
    public const string UnconfiguredCode = "tenancy_authority_unconfigured";
    public const string UnknownCode = "tenancy_authority_unknown";
    public const string UnreachableCode = "tenancy_authority_unavailable";
    public const string MismatchCode = "tenancy_authority_mismatch";
    public const string SyncingCode = "tenancy_authority_syncing";
    public const string UpdatingCode = "tenancy_authority_updating";

    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    private const string NotReadyMessage =
        "Tenant provisioning is not available in this deployment yet. Contact support if this persists.";

    private const string RetryMessage =
        "Tenant provisioning is briefly unavailable. Retry the same request in a few seconds; retries never reserve twice.";

    private const string UpdatingMessage =
        "Tenants cannot be deleted until the current TerraScale update has reached every server. Nothing was deleted. Retry in a few minutes.";

    private const string NameUpdatingMessage =
        "A tenant with this type and external ID was deleted before. It can be created or changed again once the current TerraScale update has reached every server. Retry in a few minutes.";

    public string LocalNode => replication.NodeId;

    public string LocalRegion => replication.Region;

    public TenantAuthorityRoute Resolve()
    {
        if (config.Node is not { } node)
        {
            if (!discovery.IsConfigured && discovery.GetPeers().Count == 0)
            {
                return new TenantAuthorityLocal();
            }

            LogUnconfigured(logger, TenantAuthorityConfig.NodeVariable);
            return new TenancyAuthorityUnavailable(UnconfiguredCode, NotReadyMessage, Retryable: false);
        }

        if (string.Equals(node, replication.NodeId, StringComparison.Ordinal))
        {
            return new TenantAuthorityLocal();
        }

        if (discovery.Find(node) is { } peer)
        {
            return new TenantAuthorityRemote(peer);
        }

        LogUnknown(logger, node, TenantAuthorityConfig.NodeVariable);
        return new TenancyAuthorityUnavailable(UnknownCode, NotReadyMessage, Retryable: false);
    }

    public bool Accepts(string authorityNode) =>
        config.Node is { } node
        && string.Equals(node, replication.NodeId, StringComparison.Ordinal)
        && string.Equals(authorityNode, node, StringComparison.Ordinal);

    public TenancyAuthorityUnavailable Mismatch(string authorityNode, string fromNode)
    {
        LogMismatch(logger, fromNode, authorityNode, replication.NodeId, TenantAuthorityConfig.NodeVariable);
        return new TenancyAuthorityUnavailable(MismatchCode, NotReadyMessage, Retryable: false);
    }

    public static TenancyAuthorityUnavailable Unreachable() =>
        new(UnreachableCode, RetryMessage, Retryable: true);

    public static TenancyAuthorityUnavailable Updating() =>
        new(UpdatingCode, UpdatingMessage, Retryable: true);

    public static TenancyAuthorityUnavailable NameUpdating() =>
        new(UpdatingCode, NameUpdatingMessage, Retryable: true);

    public static TenancyAuthorityUnavailable Syncing() =>
        new(SyncingCode, RetryMessage, Retryable: true);

    [LoggerMessage(EventId = 8151, Level = LogLevel.Warning, Message = "Tenant reservations are refused because this multi-peer node has no tenancy authority; set {Variable} to the same node ID on every peer")]
    private static partial void LogUnconfigured(ILogger logger, string variable);

    [LoggerMessage(EventId = 8152, Level = LogLevel.Warning, Message = "Tenant reservations are refused because the tenancy authority {Node} is not in the peer list; check {Variable} and the peer list")]
    private static partial void LogUnknown(ILogger logger, string node, string variable);

    [LoggerMessage(EventId = 8153, Level = LogLevel.Warning, Message = "Refused a tenancy command from {FromNode} addressed to authority {AuthorityNode}; this node is {LocalNode}. Align {Variable} on every peer")]
    private static partial void LogMismatch(ILogger logger, string fromNode, string authorityNode, string localNode, string variable);
}
