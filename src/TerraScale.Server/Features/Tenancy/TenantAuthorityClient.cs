using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public readonly union TenantAuthorityCallOutcome(TenantAuthorityReply, TenancyAuthorityUnavailable);

public sealed partial class TenantAuthorityClient : IDisposable
{
    public const string CommandPath = "internal/tenancy/authority";

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly ReplicationCoordinator _coordinator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TenantAuthorityClient> _logger;

    public TenantAuthorityClient(
        ReplicationConfig replication,
        ReplicationCoordinator coordinator,
        TimeProvider timeProvider,
        ILogger<TenantAuthorityClient> logger)
    {
        _replication = replication;
        _coordinator = coordinator;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient();
    }

    public async ValueTask<TenantAuthorityCallOutcome> SendAsync(
        PeerDescriptor authority,
        TenantAuthorityCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(command);
        var systemSince = await _coordinator.GetSystemPeerCursorAsync(authority.Node, cancellationToken);
        var outbound = systemSince is { } since ? command with { SystemSinceSeq = since } : command;
        var sent = await PostAsync(authority, outbound, cancellationToken);
        if (sent is TenantAuthorityReply { Status: TenantAuthorityStatuses.Ok } reply)
        {
            if (command.Kind == TenantAuthorityKinds.TenantBucket && reply.FileBookmark is { } bookmark)
            {
                _coordinator.CurrentCommitScope?.Record(FileCatalogStore.BookmarkDatabaseKey, bookmark);
            }

            var caughtUp = systemSince is { } sentSince
                && reply.SystemOps is { } ops
                && reply.SystemHasMore != true
                && await _coordinator.TryApplyInlineSystemOpsAsync(
                    authority.Node,
                    sentSince,
                    ops,
                    reply.SystemRestoreEpoch ?? 0L,
                    cancellationToken);
            if (!caughtUp)
            {
                caughtUp = await _coordinator.PullSystemFromPeerAsync(authority.Node, cancellationToken);
            }

            if (!caughtUp)
            {
                LogCatchUpPending(_logger, command.Kind, command.ProjectId, authority.Node);
            }
        }

        return sent;
    }

    public void Dispose() => _http.Dispose();

    private async ValueTask<TenantAuthorityCallOutcome> PostAsync(
        PeerDescriptor authority,
        TenantAuthorityCommand command,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_replication.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{authority.Url}/{CommandPath}", UriKind.Absolute));
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
            message.Headers.TryAddWithoutValidation(PlatformReplication.LayoutHeader, PlatformReplication.LocalLayout);
            message.Content = JsonContent.Create(command, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogRejected(_logger, command.Kind, command.ProjectId, authority.Node, (int)response.StatusCode);
                return TenantAuthority.Unreachable();
            }

            var reply = await response.Content.ReadFromJsonAsync<TenantAuthorityReply>(ServerJson.Options, linked.Token);
            if (reply is null)
            {
                LogUnreadable(_logger, command.Kind, command.ProjectId, authority.Node, "empty reply");
                return TenantAuthority.Unreachable();
            }

            return reply;
        }
        catch (HttpRequestException ex)
        {
            LogUnreachable(_logger, command.Kind, command.ProjectId, authority.Node, ex.Message);
            return TenantAuthority.Unreachable();
        }
        catch (IOException ex)
        {
            LogUnreachable(_logger, command.Kind, command.ProjectId, authority.Node, ex.Message);
            return TenantAuthority.Unreachable();
        }
        catch (JsonException ex)
        {
            LogUnreadable(_logger, command.Kind, command.ProjectId, authority.Node, ex.Message);
            return TenantAuthority.Unreachable();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(_logger, command.Kind, command.ProjectId, authority.Node, "request timed out");
            return TenantAuthority.Unreachable();
        }
    }

    [LoggerMessage(EventId = 8154, Level = LogLevel.Warning, Message = "Tenancy {Kind} command for project {ProjectId} could not reach authority {Node}: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string kind, string projectId, string node, string reason);

    [LoggerMessage(EventId = 8155, Level = LogLevel.Warning, Message = "Tenancy authority {Node} answered {StatusCode} to a {Kind} command for project {ProjectId}")]
    private static partial void LogRejected(ILogger logger, string kind, string projectId, string node, int statusCode);

    [LoggerMessage(EventId = 8156, Level = LogLevel.Warning, Message = "Tenancy authority {Node} sent an unreadable reply to a {Kind} command for project {ProjectId}: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string kind, string projectId, string node, string reason);

    [LoggerMessage(EventId = 8157, Level = LogLevel.Information, Message = "Tenancy {Kind} for project {ProjectId} committed on authority {Node}; local catch-up continues in the background")]
    private static partial void LogCatchUpPending(ILogger logger, string kind, string projectId, string node);
}
