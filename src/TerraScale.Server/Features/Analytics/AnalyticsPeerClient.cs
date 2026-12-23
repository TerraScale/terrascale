using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsPartialBucket(long Bucket, long[] Values);

public sealed record AnalyticsPartialGroup(string Group, long[] Values);

public sealed record AnalyticsPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<AnalyticsPartialBucket> Series,
    IReadOnlyList<AnalyticsPartialGroup> Endpoints)
{
    public long? NotRecordedThrough { get; init; }
}

public readonly union AnalyticsPartialOutcome(AnalyticsPartialResponse, PeerUnreachable, PeerRejected);

public readonly record struct AnalyticsPeerReady(string PeerNode);

public readonly union AnalyticsProbeOutcome(AnalyticsPeerReady, PeerUnreachable, PeerRejected);

public sealed partial class AnalyticsPeerClient : IDisposable
{
    public const string PartialPath = "internal/analytics/partial";

    public const string ProbeQuery = "probe";

    public const int MaxCallsPerPeer = 4;

    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private const string OlderBuild = "the peer does not serve cluster analytics (older build)";

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AnalyticsPeerClient> _logger;
    private readonly ConcurrentDictionary<string, PeerGate> _gates = new(StringComparer.Ordinal);

    public AnalyticsPeerClient(ReplicationConfig replication, TimeProvider timeProvider, ILogger<AnalyticsPeerClient> logger)
    {
        _replication = replication;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = AnalyticsConfig.PeerTimeout,
                MaxConnectionsPerServer = MaxCallsPerPeer,
            },
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async ValueTask<AnalyticsPartialOutcome> FetchAsync(
        PeerDescriptor peer,
        string projectId,
        AnalyticsWindow window,
        string? database,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        var gate = _gates.GetOrAdd(peer.Node, static _ => new PeerGate());
        if (gate.Closed)
        {
            if (gate.TryStartProbe(_timeProvider.GetTimestamp()))
            {
                _ = ReopenAsync(peer, gate);
            }

            return new PeerUnreachable(peer.Node, $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s", started);
        }

        var shared = budget < AnalyticsConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(projectId)}&table={(window.Table == AnalyticsWindow.MinuteTable ? "m" : "h")}&from={window.StartEpoch}&to={window.EndEpoch}&step={window.StepSeconds}");
        if (database is not null)
        {
            query += "&database=" + Uri.EscapeDataString(database);
        }

        try
        {
            await gate.Slots.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, $"more than {MaxCallsPerPeer} analytics reads to the node were waiting", started);
        }

        try
        {
            var outcome = await SendAsync(peer, $"{PartialPath}?{query}", cancellationToken, linked.Token);
            var failed = outcome switch
            {
                AnalyticsPartialResponse => false,
                PeerUnreachable => !shared || !timeout.IsCancellationRequested,
                PeerRejected => false,
            };
            if (failed)
            {
                gate.Close(RetryAt());
            }

            return outcome;
        }
        finally
        {
            gate.Slots.Release();
        }
    }

    public async ValueTask<AnalyticsProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(AnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{PartialPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new AnalyticsPeerReady(peer.Node),
                HttpStatusCode.NotFound => new PeerRejected(peer.Node, (int)response.StatusCode, OlderBuild, started),
                var other => new PeerRejected(peer.Node, (int)other, $"the peer answered {(int)other} to the analytics probe", started),
            };
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var gate in _gates.Values)
        {
            gate.Slots.Dispose();
        }
    }

    private async Task ReopenAsync(PeerDescriptor peer, PeerGate gate)
    {
        long? closedUntil = RetryAt();
        try
        {
            var probed = await ProbeAsync(peer, CancellationToken.None);
            closedUntil = probed switch
            {
                AnalyticsPeerReady => null,
                PeerUnreachable => RetryAt(),
                PeerRejected => null,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProbeCrashed(_logger, peer.Node, ex);
        }
        finally
        {
            gate.FinishProbe(closedUntil);
        }
    }

    [LoggerMessage(EventId = 7645, Level = LogLevel.Warning, Message = "Analytics probe of peer {Peer} failed unexpectedly; the peer is asked again later")]
    private static partial void LogProbeCrashed(ILogger logger, string peer, Exception exception);

    private long RetryAt() => _timeProvider.GetTimestamp() + (long)(RetryAfter.TotalSeconds * _timeProvider.TimestampFrequency);

    private async ValueTask<AnalyticsPartialOutcome> SendAsync(PeerDescriptor peer, string path, CancellationToken caller, CancellationToken deadline)
    {
        var started = _timeProvider.GetTimestamp();
        try
        {
            using var message = Request(peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, deadline);
            if (!response.IsSuccessStatusCode)
            {
                return new PeerRejected(peer.Node, (int)response.StatusCode, response.StatusCode == HttpStatusCode.NotFound
                    ? OlderBuild
                    : $"the peer answered {(int)response.StatusCode}", started);
            }

            var body = await response.Content.ReadFromJsonAsync<AnalyticsPartialResponse>(ServerJson.Options, deadline);
            return body is null ? new PeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started) : body;
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }

    private sealed class PeerGate
    {
        private readonly Lock _lock = new();
        private long? _closedUntil;
        private bool _probing;

        public SemaphoreSlim Slots { get; } = new(MaxCallsPerPeer, MaxCallsPerPeer);

        public bool Closed
        {
            get
            {
                lock (_lock)
                {
                    return _closedUntil is not null;
                }
            }
        }

        public bool TryStartProbe(long now)
        {
            lock (_lock)
            {
                if (_probing || _closedUntil is not { } until || now < until)
                {
                    return false;
                }

                _probing = true;
                return true;
            }
        }

        public void FinishProbe(long? closedUntil)
        {
            lock (_lock)
            {
                _probing = false;
                _closedUntil = closedUntil;
            }
        }

        public void Close(long until)
        {
            lock (_lock)
            {
                _closedUntil = until;
            }
        }
    }
}
