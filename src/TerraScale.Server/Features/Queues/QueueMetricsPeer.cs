using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed record QueueMetricsPartialRow(
    long BucketEpoch,
    string Database,
    string Queue,
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    long BytesSent,
    long[] WaitHist,
    long WaitMaxMs,
    long[] ProcessHist,
    long ProcessMaxMs,
    bool HasGauge,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    long? LastReceivedAtMs,
    long ObservedAtMs);

public sealed record QueueMetricsStateRow(
    string Database,
    string Queue,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    long? LastReceivedAtMs,
    long ObservedAtMs,
    long? ExpiredLeases = null,
    long? OldestExpiredLeaseAtMs = null,
    int? MaxAttempts = null,
    int? VisibilitySeconds = null,
    long? AliveAtMs = null,
    long? DeletedAtMs = null);

public sealed record QueueMetricsPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<QueueMetricsPartialRow> Rows,
    IReadOnlyList<QueueMetricsStateRow> States);

public readonly union QueueMetricsPartialOutcome(QueueMetricsPartialResponse, PeerUnreachable, PeerRejected);

public sealed class QueueMetricsPeerClient : IDisposable
{
    public const string PartialPath = "internal/analytics/queues";

    public const int MaxCallsPerPeer = 4;

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public QueueMetricsPeerClient(ReplicationConfig replication, TimeProvider timeProvider)
    {
        _replication = replication;
        _timeProvider = timeProvider;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: AnalyticsConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public async ValueTask<QueueMetricsPartialOutcome> FetchAsync(
        PeerDescriptor peer,
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        var gate = _gates.GetOrAdd(peer.Node, static _ => new SemaphoreSlim(MaxCallsPerPeer, MaxCallsPerPeer));
        using var timeout = new CancellationTokenSource(AnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(projectId)}&table={(table == AnalyticsStore.QueueHourTable ? "h" : "m")}&from={fromEpoch}&to={toEpoch}&states={(includeStates ? "1" : "0")}");
        if (database is not null)
        {
            query += "&database=" + Uri.EscapeDataString(database);
        }

        if (queue is not null)
        {
            query += "&queue=" + Uri.EscapeDataString(queue);
        }

        try
        {
            await gate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, $"more than {MaxCallsPerPeer} queue metrics reads to the node were waiting", started);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url}/{PartialPath}?{query}", UriKind.Absolute));
            request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new PeerRejected(peer.Node, (int)response.StatusCode, $"the peer answered {(int)response.StatusCode} to queue metrics", started);
            }

            var payload = await response.Content.ReadFromJsonAsync<QueueMetricsPartialResponse>(ServerJson.Options, linked.Token);
            return payload is not null
                ? payload
                : new PeerRejected(peer.Node, (int)response.StatusCode, "the peer returned an empty queue metrics body", started);
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 502, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }
}

public sealed partial class GetQueueMetricsPartialEndpoint(
    PeerAuth peerAuth,
    AnalyticsConfig config,
    AnalyticsStore store,
    ILogger<GetQueueMetricsPartialEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + QueueMetricsPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Analytics");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<QueueMetricsPartialResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ServeAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        var project = query["project"].ToString();
        var database = query["database"].ToString() is { Length: > 0 } db ? db : null;
        var queue = query["queue"].ToString() is { Length: > 0 } q ? q : null;
        var table = query["table"].ToString() switch
        {
            "m" => AnalyticsStore.QueueMinuteTable,
            "h" => AnalyticsStore.QueueHourTable,
            _ => null,
        };
        var includeStates = query["states"].ToString() == "1";
        if (!Identifiers.IsValidDocumentId(project)
            || (database is not null && !Identifiers.IsValidName(database))
            || (queue is not null && queue.Length > 128)
            || table is null
            || !TryLong(query["from"].ToString(), out var from)
            || !TryLong(query["to"].ToString(), out var to))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "project, table (m|h), from and to are required.");
        }

        var local = await store.ReadLocalQueueMetricsAsync(project, table, from, to, database, queue, includeStates, cancellationToken);
        return local switch
        {
            QueueLocalRead read => Results.Json(ToResponse(config.Node, config.Region, read), ServerJson.Options),
            AnalyticsStorageFailure failure => StorageUnavailable(failure),
        };
    }

    private IResult StorageUnavailable(AnalyticsStorageFailure failure)
    {
        LogStorageFailure(logger, failure.Message);
        return PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", "Queue metrics storage is unavailable.");
    }

    [LoggerMessage(EventId = 7681, Level = LogLevel.Error, Message = "Queue metrics peer read failed: {Reason}")]
    private static partial void LogStorageFailure(ILogger logger, string reason);

    public static QueueMetricsPartialResponse ToResponse(string node, string region, QueueLocalRead read)
    {
        var rows = new QueueMetricsPartialRow[read.Buckets.Count];
        for (var i = 0; i < read.Buckets.Count; i++)
        {
            var delta = read.Buckets[i];
            var v = delta.Values;
            rows[i] = new QueueMetricsPartialRow(
                delta.Key.BucketEpoch,
                delta.Key.Database,
                delta.Key.Queue,
                v.Sent,
                v.Received,
                v.Acknowledged,
                v.Retried,
                v.LeasesExpired,
                v.DeadLettered,
                v.Replayed,
                v.Purged,
                v.BytesSent,
                [.. v.WaitHist],
                v.WaitMaxMs,
                [.. v.ProcessHist],
                v.ProcessMaxMs,
                v.HasGauge,
                v.Ready,
                v.Delayed,
                v.InFlight,
                v.Dead,
                v.OldestReadyAgeMs,
                v.LastReceivedAtMs,
                v.ObservedAtMs);
        }

        var states = new QueueMetricsStateRow[read.States.Count];
        for (var i = 0; i < read.States.Count; i++)
        {
            var s = read.States[i];
            states[i] = new QueueMetricsStateRow(
                s.Database,
                s.Queue,
                s.Ready,
                s.Delayed,
                s.InFlight,
                s.Dead,
                s.OldestReadyAgeMs,
                s.LastReceivedAtMs,
                s.ObservedAtMs,
                s.ExpiredLeases,
                s.OldestExpiredLeaseAtMs,
                s.MaxAttempts,
                s.VisibilitySeconds,
                s.AliveAtMs,
                s.DeletedAtMs);
        }

        return new QueueMetricsPartialResponse(node, region, rows, states);
    }

    private static bool TryLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
