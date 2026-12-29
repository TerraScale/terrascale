using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed record RolloutPeerStatsQuery(
    string ProjectId,
    string App,
    string TargetVersion,
    string PreviousVersion,
    int WindowSeconds);

public sealed record RolloutPeerStatsRequest(IReadOnlyList<RolloutPeerStatsQuery> Queries);

public sealed record RolloutPeerStatsCount(
    string ProjectId,
    string App,
    long TargetTotal,
    long TargetErrors,
    long BaselineTotal,
    long BaselineErrors);

public sealed record RolloutPeerStatsResponse(
    string Node,
    string Region,
    DateTimeOffset SampledAt,
    IReadOnlyList<RolloutPeerStatsCount> Counts);

public sealed partial class HttpRolloutPeerStatsClient : IRolloutPeerStatsClient, IDisposable
{
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    private readonly AppCallWindowTracker _tracker;
    private readonly PeerDiscovery _discovery;
    private readonly ReplicationConfig _replication;
    private readonly ILogger<HttpRolloutPeerStatsClient> _logger;
    private readonly HttpClient _http;
    private int _disposed;

    public HttpRolloutPeerStatsClient(
        AppCallWindowTracker tracker,
        PeerDiscovery discovery,
        ReplicationConfig replication,
        ILogger<HttpRolloutPeerStatsClient> logger)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(logger);
        _tracker = tracker;
        _discovery = discovery;
        _replication = replication;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient(connectTimeout: TimeSpan.FromSeconds(1), maxConnectionsPerServer: 4);
    }

    public async ValueTask<ClusterWindowSample> GatherAsync(
        AppKey key,
        string targetVersion,
        string previousVersion,
        int windowSeconds,
        CancellationToken cancellationToken)
    {
        var localTarget = _tracker.Sample(key, targetVersion, windowSeconds, includePinned: true);
        var localBaseline = _tracker.Sample(key, previousVersion, windowSeconds, includePinned: false);

        var targetTotal = localTarget.Total;
        var targetErrors = localTarget.Errors;
        var baselineTotal = localBaseline.Total;
        var baselineErrors = localBaseline.Errors;
        var nodesReporting = 1;

        var peers = _discovery.GetPeers()
            .Where(peer => !string.Equals(peer.Node, _replication.NodeId, StringComparison.Ordinal)
                && _discovery.IsReachable(peer.Node))
            .ToArray();
        if (peers.Length == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return new ClusterWindowSample(
                new AppWindowSample(targetTotal, targetErrors),
                new AppWindowSample(baselineTotal, baselineErrors),
                nodesReporting);
        }

        var requestBody = new RolloutPeerStatsRequest(
        [
            new RolloutPeerStatsQuery(key.ProjectId, key.Name, targetVersion, previousVersion, windowSeconds),
        ]);

        var tasks = new Task<RolloutPeerStatsCount?>[peers.Length];
        for (var i = 0; i < peers.Length; i++)
        {
            tasks[i] = QueryPeerAsync(peers[i], requestBody, cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] is { } count)
            {
                targetTotal += Math.Max(0, count.TargetTotal);
                targetErrors += Math.Max(0, count.TargetErrors);
                baselineTotal += Math.Max(0, count.BaselineTotal);
                baselineErrors += Math.Max(0, count.BaselineErrors);
                nodesReporting++;
            }
        }

        return new ClusterWindowSample(
            new AppWindowSample(targetTotal, targetErrors),
            new AppWindowSample(baselineTotal, baselineErrors),
            nodesReporting);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _http.Dispose();
        }
    }

    private async Task<RolloutPeerStatsCount?> QueryPeerAsync(
        PeerDescriptor peer,
        RolloutPeerStatsRequest payload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(peer.Url))
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(PeerTimeout);

        try
        {
            var url = $"{peer.Url.TrimEnd('/')}/{AppRolloutStatsEndpoint.Path}";
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload, options: ServerJson.Options),
            };
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);

            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogPeerStatsFailed(_logger, peer.Node, (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadFromJsonAsync<RolloutPeerStatsResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            return body?.Counts is { Count: > 0 } ? body.Counts[0] : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            LogPeerStatsError(_logger, peer.Node);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Peer {Node} returned HTTP {Status} for rollout stats query.")]
    private static partial void LogPeerStatsFailed(ILogger logger, string node, int status);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Peer {Node} did not answer rollout stats query.")]
    private static partial void LogPeerStatsError(ILogger logger, string node);
}

public sealed class AppRolloutStatsEndpoint(
    PeerAuth auth,
    ReplicationConfig replication,
    TimeProvider time,
    AppCallWindowTracker? tracker = null) : Endpoint<RolloutPeerStatsRequest, IResult>
{
    public const string Path = "internal/hosting/rollout-stats";
    private const int MaxQueriesPerRequest = 256;

    public override void Configure()
    {
        Post("/" + Path);
        AuthenticateInHandler();
        Tags("App hosting");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<RolloutPeerStatsResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(RolloutPeerStatsRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => tracker is null ? AppEndpointSupport.Disabled() : Answer(tracker, request),
        });

    private IResult Answer(AppCallWindowTracker activeTracker, RolloutPeerStatsRequest request)
    {
        if (request?.Queries is null || request.Queries.Count > MaxQueriesPerRequest)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid rollout stats query batch.");
        }

        var counts = new List<RolloutPeerStatsCount>(request.Queries.Count);
        for (var i = 0; i < request.Queries.Count; i++)
        {
            var q = request.Queries[i];
            if (!AppOrigins.IsValidProjectId(q.ProjectId)
                || !AppOrigins.IsValidName(q.App)
                || !AppOrigins.IsValidVersion(q.TargetVersion)
                || !AppOrigins.IsValidVersion(q.PreviousVersion))
            {
                continue;
            }

            var key = new AppKey(q.ProjectId, q.App);
            var target = activeTracker.Sample(key, q.TargetVersion, q.WindowSeconds, includePinned: true);
            var baseline = activeTracker.Sample(key, q.PreviousVersion, q.WindowSeconds, includePinned: false);
            counts.Add(new RolloutPeerStatsCount(
                q.ProjectId,
                q.App,
                target.Total,
                target.Errors,
                baseline.Total,
                baseline.Errors));
        }

        return Results.Json(
            new RolloutPeerStatsResponse(replication.NodeId, replication.Region, time.GetUtcNow(), counts),
            ServerJson.Options);
    }
}
