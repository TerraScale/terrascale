using System.Globalization;
using System.Text.Json;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed class GetAppLogStreamEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppLogGatherer? gatherer = null)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/logs");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app logs");
        Description("Gathers request and guest log entries from all servers with cursor paging, optional level (debug, info, warn, error) and kind (request, guest) filters. Names any servers that did not answer. Logs are kept in memory per server and scrubbed before retention. Requires Admin, or apps:logs for API keys.");
        QueryParameter("limit", "Optional page size per server (1-1000, default 100).", JsonSchemaType.Integer);
        QueryParameter("cursor", "Opaque multi-server cursor returned by the previous page.", JsonSchemaType.String);
        QueryParameter("level", "Optional minimum guest log level: debug, info, warn or error.", JsonSchemaType.String);
        QueryParameter("tenantId", "Filter by tenant ID.", JsonSchemaType.String);
        QueryParameter("kind", "Optional entry kind: request or guest.", JsonSchemaType.String);
        Produces<AppLogsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || gatherer is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, _) =>
        {
            var limit = DefaultLimit;
            var rawLimit = HttpContext.Request.Query["limit"];
            if (rawLimit.Count > 1 || (rawLimit.Count == 1
                && (!int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > MaxLimit)))
            {
                return AppManagementSupport.BadRequest($"limit must be an integer between 1 and {MaxLimit}.");
            }

            if (!AppLogWire.TryParseLevel(HttpContext.Request.Query["level"].ToString(), out var level))
            {
                return AppManagementSupport.BadRequest("level must be debug, info, warn or error.");
            }

            if (!AppLogWire.TryParseKind(HttpContext.Request.Query["kind"].ToString(), out var kind))
            {
                return AppManagementSupport.BadRequest("kind must be request or guest.");
            }

            var tenantValues = HttpContext.Request.Query["tenantId"];
            var tenantId = tenantValues.FirstOrDefault();
            if (tenantValues.Count > 0 && (tenantValues.Count != 1 || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128))
            {
                return AppManagementSupport.BadRequest("Provide one tenant ID.");
            }

            var rawCursor = HttpContext.Request.Query["cursor"].ToString();
            if (!AppLogWire.TryDecodeCursors(rawCursor, out var cursors))
            {
                return AppManagementSupport.BadRequest("cursor is invalid.");
            }

            return await gatherer.GatherAsync(key, limit, cursors, level, kind, tenantId, cancellationToken).ConfigureAwait(false) switch
            {
                AppLogsResponse response => Results.Json(response, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
    }
}

public sealed class StreamAppLogsEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppLogStream? logs = null,
    AppLogPeerClient? peerClient = null,
    AppLogGatherer? gatherer = null,
    PeerDiscovery? discovery = null,
    ReplicationConfig? replication = null,
    TimeProvider? time = null)
    : EndpointWithoutRequest<IResult>
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxStream = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(15);

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/logs/stream");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Stream app logs");
        Description("Streams live request and guest logs from all servers as server-sent events: event log carries an entry, event gap reports dropped entries, and event servers names answering and unavailable servers. Ends after 30 minutes; reconnect to continue. Requires Admin, or apps:logs for API keys.");
        QueryParameter("level", "Optional minimum guest log level: debug, info, warn or error.", JsonSchemaType.String);
        QueryParameter("tenantId", "Filter by tenant ID.", JsonSchemaType.String);
        QueryParameter("kind", "Optional entry kind: request or guest.", JsonSchemaType.String);
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || logs is null || peerClient is null || gatherer is null || discovery is null || replication is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, (key, _) =>
        {
            if (!AppLogWire.TryParseLevel(HttpContext.Request.Query["level"].ToString(), out var level))
            {
                return ValueTask.FromResult(AppManagementSupport.BadRequest("level must be debug, info, warn or error."));
            }

            if (!AppLogWire.TryParseKind(HttpContext.Request.Query["kind"].ToString(), out var kind))
            {
                return ValueTask.FromResult(AppManagementSupport.BadRequest("kind must be request or guest."));
            }

            var tenantValues = HttpContext.Request.Query["tenantId"];
            var tenantId = tenantValues.FirstOrDefault();
            if (tenantValues.Count > 0 && (tenantValues.Count != 1 || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128))
            {
                return ValueTask.FromResult(AppManagementSupport.BadRequest("Provide one tenant ID."));
            }

            var context = HttpContext;
            var projectId = key.ProjectId;
            return ValueTask.FromResult(Sse.Stream(async (client, token) =>
            {
                var until = time.GetUtcNow() + MaxStream;
                var recheckAt = time.GetUtcNow() + RecheckInterval;
                var nextPeerPoll = time.GetUtcNow() + PollInterval;
                var (peerCursors, initialServers, initialUnavailable) = await gatherer.SnapshotHeadsAsync(key, level, kind, token).ConfigureAwait(false);
                var lastServersKey = BuildServersKey(initialServers, initialUnavailable);
                await client.SendEventAsync(
                    "servers",
                    [JsonSerializer.Serialize(new AppLogServersEvent(initialServers, initialUnavailable), HostingJson.Options)],
                    cancellationToken: token).ConfigureAwait(false);

                using var subscription = logs.Subscribe(key, level: level, kind: kind, tenantId: tenantId);
                while (!token.IsCancellationRequested && !client.IsClosed && time.GetUtcNow() < until)
                {
                    var now = time.GetUtcNow();
                    if (now >= recheckAt)
                    {
                        if (await auth.AuthorizeProjectAsync(context, projectId, token).ConfigureAwait(false) is not AuthorizedProjectAccess)
                        {
                            return;
                        }

                        recheckAt = now + RecheckInterval;
                    }

                    var sentAny = false;
                    var dropped = subscription.TakeDropped();
                    if (dropped > 0)
                    {
                        sentAny = true;
                        await client.SendEventAsync(
                            "gap",
                            [JsonSerializer.Serialize(new AppLogGapEvent(replication.NodeId, dropped), HostingJson.Options)],
                            cancellationToken: token).ConfigureAwait(false);
                    }

                    while (subscription.Reader.TryRead(out var localItem))
                    {
                        sentAny = true;
                        var view = AppLogWire.ToView(replication.NodeId, localItem);
                        await client.SendEventAsync(
                            "log",
                            [JsonSerializer.Serialize(view, HostingJson.Options)],
                            cancellationToken: token).ConfigureAwait(false);
                    }

                    if (now >= nextPeerPoll)
                    {
                        nextPeerPoll = now + PollInterval;
                        var peers = discovery.GetPeers();
                        if (peers.Count > 0)
                        {
                            var servers = new List<string>(peers.Count + 1) { replication.NodeId };
                            var unavailable = new List<AppUnavailableServer>();
                            var tasks = new Task<(PeerDescriptor Peer, AppLogPeerClient.Outcome Outcome)>[peers.Count];
                            for (var i = 0; i < peers.Count; i++)
                            {
                                var peer = peers[i];
                                var after = peerCursors.GetValueOrDefault(peer.Node);
                                tasks[i] = PollPeerAsync(peerClient, peer, key, after, level, kind, tenantId, token);
                            }

                            var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
                            for (var i = 0; i < outcomes.Length; i++)
                            {
                                var (peer, outcome) = outcomes[i];
                                switch (outcome)
                                {
                                    case AppPeerLogsResponse ok:
                                        servers.Add(peer.Node);
                                        if (!string.IsNullOrEmpty(ok.NextCursor))
                                        {
                                            peerCursors[peer.Node] = ok.NextCursor;
                                        }

                                        if (ok.Gap && ok.Missed > 0)
                                        {
                                            sentAny = true;
                                            await client.SendEventAsync(
                                                "gap",
                                                [JsonSerializer.Serialize(new AppLogGapEvent(peer.Node, ok.Missed), HostingJson.Options)],
                                                cancellationToken: token).ConfigureAwait(false);
                                        }

                                        for (var j = 0; j < ok.Items.Count; j++)
                                        {
                                            sentAny = true;
                                            await client.SendEventAsync(
                                                "log",
                                                [JsonSerializer.Serialize(ok.Items[j], HostingJson.Options)],
                                                cancellationToken: token).ConfigureAwait(false);
                                        }
                                        break;
                                    case AppUnavailableServer down:
                                        unavailable.Add(down);
                                        break;
                                }
                            }

                            servers.Sort(StringComparer.Ordinal);
                            unavailable.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Node, b.Node));
                            var keyNow = BuildServersKey(servers, unavailable);
                            if (!string.Equals(keyNow, lastServersKey, StringComparison.Ordinal))
                            {
                                lastServersKey = keyNow;
                                sentAny = true;
                                await client.SendEventAsync(
                                    "servers",
                                    [JsonSerializer.Serialize(new AppLogServersEvent(servers, unavailable), HostingJson.Options)],
                                    cancellationToken: token).ConfigureAwait(false);
                            }
                        }

                        if (!sentAny)
                        {
                            await client.CommentAsync("keep-alive", token).ConfigureAwait(false);
                        }
                    }

                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    delayCts.CancelAfter(TimeSpan.FromMilliseconds(250));
                    try
                    {
                        await subscription.Reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                    }
                }
            }));
        }, cancellationToken);
    }

    private static async Task<(PeerDescriptor Peer, AppLogPeerClient.Outcome Outcome)> PollPeerAsync(
        AppLogPeerClient client,
        PeerDescriptor peer,
        AppKey key,
        string? after,
        AppLogLevel? level,
        AppLogKind? kind,
        string? tenantId,
        CancellationToken cancellationToken) =>
        (peer, await client.FetchAsync(peer, key, 200, after, level, kind, tenantId, cancellationToken).ConfigureAwait(false));

    private static string BuildServersKey(List<string> servers, List<AppUnavailableServer> unavailable)
    {
        var up = string.Join(',', servers);
        var down = string.Join(',', unavailable.Select(static s => $"{s.Node}:{s.Reason}"));
        return $"{up}|{down}";
    }
}
