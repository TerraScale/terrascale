using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

internal static class AppLogWire
{
    internal static bool TryParseLevel(string? raw, out AppLogLevel? level)
    {
        if (string.IsNullOrEmpty(raw))
        {
            level = null;
            return true;
        }

        switch (raw.ToLowerInvariant())
        {
            case "debug":
                level = AppLogLevel.Debug;
                return true;
            case "info":
                level = AppLogLevel.Info;
                return true;
            case "warn":
                level = AppLogLevel.Warn;
                return true;
            case "error":
                level = AppLogLevel.Error;
                return true;
            default:
                level = null;
                return false;
        }
    }

    internal static bool TryParseKind(string? raw, out AppLogKind? kind)
    {
        if (string.IsNullOrEmpty(raw))
        {
            kind = null;
            return true;
        }

        switch (raw.ToLowerInvariant())
        {
            case "request":
                kind = AppLogKind.Request;
                return true;
            case "guest":
                kind = AppLogKind.Guest;
                return true;
            default:
                kind = null;
                return false;
        }
    }

    internal static string FormatLevel(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => "debug",
        AppLogLevel.Info => "info",
        AppLogLevel.Warn => "warn",
        AppLogLevel.Error => "error",
        _ => "info",
    };

    internal static string FormatKind(AppLogKind kind) => kind switch
    {
        AppLogKind.Request => "request",
        AppLogKind.Guest => "guest",
        _ => "request",
    };

    internal static string FormatTrigger(AppTrigger trigger) => trigger switch
    {
        AppTrigger.Http => "http",
        AppTrigger.Upload => "upload",
        AppTrigger.Live => "live",
        AppTrigger.Proxy => "proxy",
        AppTrigger.Socket => "socket",
        AppTrigger.Cron => "cron",
        AppTrigger.Queue => "queue",
        AppTrigger.Job => "job",
        AppTrigger.Payment => "payment",
        AppTrigger.Preflight => "preflight",
        _ => "http",
    };

    internal static AppLogItemView ToView(string node, AppLogItem item) => item switch
    {
        AppRequestLogEntry req => new AppLogItemView(
            Kind: "request",
            Node: node,
            Sequence: req.Sequence,
            At: req.At,
            Version: req.Version,
            Method: req.Method,
            Path: req.Path,
            Status: req.Status,
            DurationMs: req.DurationMs,
            Trigger: FormatTrigger(req.Trigger),
            ErrorCode: req.ErrorCode, TenantId: req.TenantId),
        AppGuestLogEntry guest => new AppLogItemView(
            Kind: "guest",
            Node: node,
            Sequence: guest.Sequence,
            At: guest.At,
            Version: guest.Version,
            Level: FormatLevel(guest.Level),
            Message: guest.Message,
            Fields: guest.Fields,
            InvocationId: guest.InvocationId, TenantId: guest.TenantId),
    };

    internal static bool TryDecodeCursors(string? raw, out Dictionary<string, string> cursors)
    {
        cursors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(raw))
        {
            return true;
        }

        if (raw.Length > 8192 || !Base64Url.IsValid(raw))
        {
            return false;
        }

        var buffer = new byte[Base64Url.GetMaxDecodedLength(raw.Length)];
        if (!Base64Url.TryDecodeFromChars(raw, buffer, out var written) || written == 0)
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(buffer.AsSpan(0, written), HostingJson.Options);
            if (parsed is null)
            {
                return false;
            }

            foreach (var (node, value) in parsed)
            {
                if (string.IsNullOrEmpty(node) || node.Length > 128 || string.IsNullOrEmpty(value) || value.Length > 64)
                {
                    return false;
                }

                cursors[node] = value;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string? EncodeCursors(IReadOnlyDictionary<string, string> cursors)
    {
        if (cursors.Count == 0)
        {
            return null;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(cursors, HostingJson.Options);
        return Base64Url.EncodeToString(json);
    }

    internal static string ReplaceSequence(string? localCursor, long sequence)
    {
        if (!string.IsNullOrEmpty(localCursor))
        {
            var sep = localCursor.IndexOf(':');
            if (sep > 0)
            {
                return string.Concat(localCursor.AsSpan(0, sep + 1), sequence.ToString(CultureInfo.InvariantCulture));
            }
        }

        return $"1:{sequence.ToString(CultureInfo.InvariantCulture)}";
    }
}

public sealed class AppLogPeerClient : IDisposable
{
    public const string PeerPath = "internal/hosting/logs";
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;

    public AppLogPeerClient(ReplicationConfig replication)
    {
        _replication = replication;
        _http = InternalPeerHttpFactory.CreateClient(connectTimeout: PeerTimeout, maxConnectionsPerServer: 8);
    }

    public readonly union Outcome(AppPeerLogsResponse, AppUnavailableServer);

    public async ValueTask<Outcome> FetchAsync(
        PeerDescriptor peer,
        AppKey key,
        int limit,
        string? after,
        AppLogLevel? level,
        AppLogKind? kind,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var query = new StringBuilder(128);
        query.Append("projectId=").Append(Uri.EscapeDataString(key.ProjectId));
        query.Append("&app=").Append(Uri.EscapeDataString(key.Name));
        query.Append("&limit=").Append(limit.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(after))
        {
            query.Append("&after=").Append(Uri.EscapeDataString(after));
        }
        if (level is { } lvl)
        {
            query.Append("&level=").Append(AppLogWire.FormatLevel(lvl));
        }
        if (tenantId is not null)
        {
            query.Append("&tenantId=").Append(Uri.EscapeDataString(tenantId));
        }
        if (kind is { } k)
        {
            query.Append("&kind=").Append(AppLogWire.FormatKind(k));
        }

        using var timeout = new CancellationTokenSource(PeerTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var uri = new Uri($"{peer.Url.TrimEnd('/')}/{PeerPath}?{query}", UriKind.Absolute);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            request.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AppUnavailableServer(peer.Node, peer.Region, $"HTTP {(int)response.StatusCode}");
            }

            var body = await response.Content.ReadFromJsonAsync<AppPeerLogsResponse>(HostingJson.Options, linked.Token).ConfigureAwait(false);
            if (body is not null && tenantId is not null && body.Items.Any(item => item.TenantId != tenantId))
            {
                return new AppUnavailableServer(peer.Node, peer.Region, "Tenant filter unavailable");
            }

            return body is null
                ? new AppUnavailableServer(peer.Node, peer.Region, "Empty response")
                : body;
        }
        catch (HttpRequestException)
        {
            return new AppUnavailableServer(peer.Node, peer.Region, "Peer unavailable");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppUnavailableServer(peer.Node, peer.Region, "Timed out");
        }
        catch (JsonException)
        {
            return new AppUnavailableServer(peer.Node, peer.Region, "Invalid response");
        }
        catch (IOException)
        {
            return new AppUnavailableServer(peer.Node, peer.Region, "Peer unavailable");
        }
    }

    public void Dispose() => _http.Dispose();
}

public sealed class AppLogGatherer(
    AppLogStream logs,
    AppLogPeerClient peerClient,
    PeerDiscovery discovery,
    ReplicationConfig replication,
    ServerConfig config)
{
    public readonly union GatherResult(AppLogsResponse, HostingError);

    public async ValueTask<GatherResult> GatherAsync(
        AppKey key,
        int limit,
        Dictionary<string, string> cursors,
        AppLogLevel? level,
        AppLogKind? kind,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var localAfter = cursors.GetValueOrDefault(replication.NodeId);
        var localOutcome = logs.Read(key, limit, localAfter, level, kind, tenantId);
        if (localOutcome is not AppLogStreamPage localPage)
        {
            return localOutcome switch
            {
                HostingError error => error,
                AppLogStreamPage => HostingError.Failed(),
            };
        }

        var localItems = new AppLogItemView[localPage.Items.Count];
        for (var i = 0; i < localPage.Items.Count; i++)
        {
            localItems[i] = AppLogWire.ToView(replication.NodeId, localPage.Items[i]);
        }

        var localResponse = new AppPeerLogsResponse(
            replication.NodeId,
            config.Region,
            localItems,
            localPage.NextCursor,
            localPage.HasMore,
            localPage.Retained,
            localPage.RetainedBytes,
            localPage.Missed,
            localPage.Gap);

        var peers = discovery.GetPeers();
        var peerTasks = new Task<AppLogPeerClient.Outcome>[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            var after = cursors.GetValueOrDefault(peer.Node);
            peerTasks[i] = peerClient.FetchAsync(peer, key, limit, after, level, kind, tenantId, cancellationToken).AsTask();
        }

        var responses = new List<AppPeerLogsResponse>(peers.Count + 1) { localResponse };
        var unavailable = new List<AppUnavailableServer>();
        var nextCursors = new Dictionary<string, string>(cursors, StringComparer.Ordinal);
        var servers = new List<string>(peers.Count + 1) { replication.NodeId };

        if (peerTasks.Length > 0)
        {
            var results = await Task.WhenAll(peerTasks).ConfigureAwait(false);
            for (var i = 0; i < results.Length; i++)
            {
                switch (results[i])
                {
                    case AppPeerLogsResponse ok:
                        responses.Add(ok);
                        servers.Add(peers[i].Node);
                        break;
                    case AppUnavailableServer down:
                        unavailable.Add(down);
                        break;
                }
            }
        }

        var merged = new List<(string Node, AppLogItemView Item)>();
        var gap = false;
        long missed = 0;
        var hasMore = false;
        var responseByNode = new Dictionary<string, AppPeerLogsResponse>(StringComparer.Ordinal);
        for (var i = 0; i < responses.Count; i++)
        {
            var r = responses[i];
            responseByNode[r.Node] = r;
            if (r.Gap)
            {
                gap = true;
                missed += r.Missed;
            }
            if (r.HasMore)
            {
                hasMore = true;
            }
            for (var j = 0; j < r.Items.Count; j++)
            {
                merged.Add((r.Node, r.Items[j]));
            }
        }

        merged.Sort(static (a, b) =>
        {
            var cmp = a.Item.At.CompareTo(b.Item.At);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = StringComparer.Ordinal.Compare(a.Node, b.Node);
            return cmp != 0 ? cmp : a.Item.Sequence.CompareTo(b.Item.Sequence);
        });

        var take = Math.Min(limit, merged.Count);
        if (merged.Count > limit)
        {
            hasMore = true;
        }

        var items = new AppLogItemView[take];
        var includedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastSeqByNode = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < take; i++)
        {
            var (node, item) = merged[i];
            items[i] = item;
            includedCounts[node] = includedCounts.GetValueOrDefault(node) + 1;
            lastSeqByNode[node] = item.Sequence;
        }

        foreach (var (node, response) in responseByNode)
        {
            var included = includedCounts.GetValueOrDefault(node);
            if (included < response.Items.Count)
            {
                if (lastSeqByNode.TryGetValue(node, out var lastSeq))
                {
                    nextCursors[node] = AppLogWire.ReplaceSequence(response.NextCursor ?? cursors.GetValueOrDefault(node), lastSeq);
                }
            }
            else if (!string.IsNullOrEmpty(response.NextCursor))
            {
                nextCursors[node] = response.NextCursor;
            }
        }

        servers.Sort(StringComparer.Ordinal);
        unavailable.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Node, b.Node));
        return new AppLogsResponse(items, AppLogWire.EncodeCursors(nextCursors), hasMore, gap, missed, servers, unavailable);
    }

    public async ValueTask<(Dictionary<string, string> Cursors, List<string> Servers, List<AppUnavailableServer> Unavailable)> SnapshotHeadsAsync(
        AppKey key,
        AppLogLevel? level,
        AppLogKind? kind,
        CancellationToken cancellationToken)
    {
        var cursors = new Dictionary<string, string>(StringComparer.Ordinal);
        var servers = new List<string> { replication.NodeId };
        var unavailable = new List<AppUnavailableServer>();

        var localCursor = ReadLocalTail(key, level, kind);
        if (!string.IsNullOrEmpty(localCursor))
        {
            cursors[replication.NodeId] = localCursor;
        }

        var peers = discovery.GetPeers();
        var tasks = new Task<(PeerDescriptor Peer, AppLogPeerClient.Outcome Outcome)>[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            tasks[i] = FetchPeerTailAsync(peer, key, level, kind, cancellationToken);
        }

        if (tasks.Length > 0)
        {
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            for (var i = 0; i < results.Length; i++)
            {
                var (peer, outcome) = results[i];
                switch (outcome)
                {
                    case AppPeerLogsResponse ok:
                        servers.Add(peer.Node);
                        if (!string.IsNullOrEmpty(ok.NextCursor))
                        {
                            cursors[peer.Node] = ok.NextCursor;
                        }
                        break;
                    case AppUnavailableServer down:
                        unavailable.Add(down);
                        break;
                }
            }
        }

        servers.Sort(StringComparer.Ordinal);
        unavailable.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Node, b.Node));
        return (cursors, servers, unavailable);
    }

    private string? ReadLocalTail(AppKey key, AppLogLevel? level, AppLogKind? kind)
    {
        string? cursor = null;
        var limit = logs.Limits.MaxEntriesPerApp;
        for (var i = 0; i < 4; i++)
        {
            var read = logs.Read(key, limit, cursor, level, kind);
            if (read is not AppLogStreamPage page)
            {
                break;
            }

            cursor = page.NextCursor;
            if (!page.HasMore)
            {
                break;
            }
        }

        return cursor;
    }

    private async Task<(PeerDescriptor Peer, AppLogPeerClient.Outcome Outcome)> FetchPeerTailAsync(
        PeerDescriptor peer,
        AppKey key,
        AppLogLevel? level,
        AppLogKind? kind,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        AppLogPeerClient.Outcome last = new AppUnavailableServer(peer.Node, peer.Region, "No response");
        for (var i = 0; i < 4; i++)
        {
            last = await peerClient.FetchAsync(peer, key, logs.Limits.MaxEntriesPerApp, cursor, level, kind, null, cancellationToken).ConfigureAwait(false);
            if (last is not AppPeerLogsResponse page)
            {
                return (peer, last);
            }

            cursor = page.NextCursor;
            if (!page.HasMore)
            {
                return (peer, page);
            }
        }

        return (peer, last);
    }
}

public sealed class GetPeerAppLogsEndpoint(
    PeerAuth auth,
    ReplicationConfig replication,
    ServerConfig config,
    AppLogStream? logs = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppLogPeerClient.PeerPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppPeerLogsResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => ReadLocal(),
        });

    private IResult ReadLocal()
    {
        if (logs is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "hosting_disabled", "App hosting is disabled.");
        }

        var projectId = HttpContext.Request.Query["projectId"].ToString();
        var appName = HttpContext.Request.Query["app"].ToString();
        if (!AppOrigins.IsValidProjectId(projectId) || !AppOrigins.IsValidName(appName))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid projectId or app.");
        }

        var limit = 100;
        var rawLimit = HttpContext.Request.Query["limit"];
        if (rawLimit.Count > 1 || (rawLimit.Count == 1
            && (!int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit < 1 || limit > logs.Limits.MaxEntriesPerApp)))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid limit.");
        }

        if (!AppLogWire.TryParseLevel(HttpContext.Request.Query["level"].ToString(), out var level)
            || !AppLogWire.TryParseKind(HttpContext.Request.Query["kind"].ToString(), out var kind))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid level or kind.");
        }

        var after = HttpContext.Request.Query["after"].ToString();
        var key = new AppKey(projectId, appName);
        return logs.Read(key, limit, string.IsNullOrEmpty(after) ? null : after, level, kind, HttpContext.Request.Query["tenantId"].FirstOrDefault()) switch
        {
            AppLogStreamPage page => Results.Json(
                new AppPeerLogsResponse(
                    replication.NodeId,
                    config.Region,
                    page.Items.Select(item => AppLogWire.ToView(replication.NodeId, item)).ToArray(),
                    page.NextCursor,
                    page.HasMore,
                    page.Retained,
                    page.RetainedBytes,
                    page.Missed,
                    page.Gap),
                HostingJson.Options),
            HostingError error => PeerAuth.ErrorResult(error.Status, error.Code, error.Message),
        };
    }
}
