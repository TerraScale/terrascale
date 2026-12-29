using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed partial class CustomMetricsPeerClient : IDisposable
{
    public const string PartialPath = "internal/hosting/custom-metrics/partial";
    public const string ProbeQuery = "probe";
    public const int MaxCallsPerPeer = 4;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CustomMetricsPeerClient> _logger;
    private readonly ConcurrentDictionary<string, PeerGate> _gates = new(StringComparer.Ordinal);

    public CustomMetricsPeerClient(
        ReplicationConfig replication,
        TimeProvider timeProvider,
        ILogger<CustomMetricsPeerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _replication = replication;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: CustomMetricsConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public async ValueTask<CustomMetricsPartialOutcome> FetchAsync(
        PeerDescriptor peer,
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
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

            return new CustomMetricsPeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started);
        }

        var shared = budget < CustomMetricsConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var table = window.Table == CustomMetricsWindow.MinuteTable ? "m" : "h";
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&table={table}&from={window.StartEpoch}&to={window.EndEpoch}&step={window.StepSeconds}");
        if (!string.IsNullOrEmpty(nameFilter))
        {
            query += "&name=" + Uri.EscapeDataString(nameFilter);
        }

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CustomMetricsPeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} custom metrics reads to the node were waiting",
                started);
        }

        try
        {
            var outcome = await SendAsync(peer, $"{PartialPath}?{query}", cancellationToken, linked.Token).ConfigureAwait(false);
            var failed = outcome switch
            {
                CustomMetricsPartialResponse => false,
                CustomMetricsPeerUnreachable => !shared || !timeout.IsCancellationRequested,
                CustomMetricsPeerRejected => false,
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

    public async ValueTask<CustomMetricsProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(CustomMetricsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{PartialPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new CustomMetricsPeerReady(peer.Node),
                HttpStatusCode.NotFound => new CustomMetricsPeerRejected(peer.Node, (int)response.StatusCode, "the peer does not serve app custom metrics", started),
                var other => new CustomMetricsPeerRejected(peer.Node, (int)other, $"the peer answered {(int)other} to the custom metrics probe", started),
            };
        }
        catch (HttpRequestException ex)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, ex.Message, started);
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
                CustomMetricsPeerReady => null,
                CustomMetricsPeerUnreachable => RetryAt(),
                CustomMetricsPeerRejected => null,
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

    private async ValueTask<CustomMetricsPartialOutcome> SendAsync(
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
                return new CustomMetricsPeerRejected(peer.Node, (int)response.StatusCode, $"the peer answered {(int)response.StatusCode}", started);
            }

            var body = await response.Content.ReadFromJsonAsync<CustomMetricsPartialResponse>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? new CustomMetricsPeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started)
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new CustomMetricsPeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new CustomMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url.TrimEnd('/')}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }

    [LoggerMessage(EventId = 7530, Level = LogLevel.Warning, Message = "App custom metrics probe of peer {Peer} failed unexpectedly")]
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
