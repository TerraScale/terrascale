using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsPeerClient : IDisposable
{
    public const string PartialPath = "internal/hosting/metrics/partial";
    public const string ProbeQuery = "probe";
    public const int MaxCallsPerPeer = 4;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AppMetricsPeerClient> _logger;
    private readonly ConcurrentDictionary<string, PeerGate> _gates = new(StringComparer.Ordinal);

    public AppMetricsPeerClient(
        ReplicationConfig replication,
        TimeProvider timeProvider,
        ILogger<AppMetricsPeerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _replication = replication;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: AppMetricsConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public async ValueTask<AppMetricsPartialOutcome> FetchAsync(
        PeerDescriptor peer,
        AppKey key,
        AppMetricsWindow window,
        string? release,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(key);
        var started = _timeProvider.GetTimestamp();
        var gate = _gates.GetOrAdd(peer.Node, static _ => new PeerGate());
        if (gate.Closed)
        {
            if (gate.TryStartProbe(_timeProvider.GetTimestamp()))
            {
                _ = ReopenAsync(peer, gate);
            }

            return new AppMetricsPeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started);
        }

        var shared = budget < AppMetricsConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var table = window.Table == AppMetricsWindow.MinuteTable ? "m" : "h";
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&table={table}&from={window.StartEpoch}&to={window.EndEpoch}&step={window.StepSeconds}");
        if (!string.IsNullOrEmpty(release))
        {
            query += "&release=" + Uri.EscapeDataString(release);
        }

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppMetricsPeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} app metrics reads to the node were waiting",
                started);
        }

        try
        {
            var outcome = await SendAsync(peer, $"{PartialPath}?{query}", cancellationToken, linked.Token).ConfigureAwait(false);
            var failed = outcome switch
            {
                AppMetricsPartialResponse => false,
                AppMetricsPeerUnreachable => !shared || !timeout.IsCancellationRequested,
                AppMetricsPeerRejected => false,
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

    public async ValueTask<AppMetricsProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(AppMetricsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{PartialPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new AppMetricsPeerReady(peer.Node),
                HttpStatusCode.NotFound => new AppMetricsPeerRejected(peer.Node, (int)response.StatusCode, "the peer does not serve app metrics", started),
                var other => new AppMetricsPeerRejected(peer.Node, (int)other, $"the peer answered {(int)other} to the app metrics probe", started),
            };
        }
        catch (HttpRequestException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppMetricsPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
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
            var probed = await ProbeAsync(peer, CancellationToken.None).ConfigureAwait(false);
            closedUntil = probed switch
            {
                AppMetricsPeerReady => null,
                AppMetricsPeerUnreachable => RetryAt(),
                AppMetricsPeerRejected => null,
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

    private long RetryAt() => _timeProvider.GetTimestamp() + (long)(RetryAfter.TotalSeconds * _timeProvider.TimestampFrequency);

    private async ValueTask<AppMetricsPartialOutcome> SendAsync(
        PeerDescriptor peer,
        string path,
        CancellationToken caller,
        CancellationToken deadline)
    {
        var started = _timeProvider.GetTimestamp();
        try
        {
            using var message = Request(peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, deadline).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AppMetricsPeerRejected(
                    peer.Node,
                    (int)response.StatusCode,
                    $"the peer answered {(int)response.StatusCode}",
                    started);
            }

            var body = await response.Content.ReadFromJsonAsync<AppMetricsPartialResponse>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? new AppMetricsPeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started)
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new AppMetricsPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new AppMetricsPeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url.TrimEnd('/')}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }

    [LoggerMessage(EventId = 7460, Level = LogLevel.Warning, Message = "App metrics probe of peer {Peer} failed unexpectedly")]
    private static partial void LogProbeCrashed(ILogger logger, string peer, Exception exception);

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
