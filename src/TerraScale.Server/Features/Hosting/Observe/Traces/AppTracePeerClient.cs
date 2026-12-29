using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed partial class AppTracePeerClient : IDisposable
{
    public const string ListPath = "internal/hosting/traces/list";
    public const string GetPath = "internal/hosting/traces/get";
    public const string ProbeQuery = "probe";
    public const int MaxCallsPerPeer = 4;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AppTracePeerClient> _logger;
    private readonly ConcurrentDictionary<string, PeerGate> _gates = new(StringComparer.Ordinal);

    public AppTracePeerClient(
        ReplicationConfig replication,
        TimeProvider timeProvider,
        ILogger<AppTracePeerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _replication = replication;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: AppTraceConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public async ValueTask<AppTracePeerListOutcome> FetchListAsync(
        PeerDescriptor peer,
        AppKey key,
        AppTraceListQuery query,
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

            return new AppTracePeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started);
        }

        var shared = budget < AppTraceConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        var sortToken = query.Sort == AppTraceSort.Slowest ? "slowest" : "recent";
        var qs = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&fromMs={query.FromMs}&toMs={query.ToMs}&sort={sortToken}&limit={query.Limit}");
        if (query.TenantId is not null)
        {
            qs += "&tenantId=" + Uri.EscapeDataString(query.TenantId);
        }

        if (!string.IsNullOrEmpty(query.Route))
        {
            var rawRoute = query.RoutePrefix ? query.Route + "*" : query.Route;
            qs += "&route=" + Uri.EscapeDataString(rawRoute);
        }

        if (query.Status.ToQueryToken() is { } statusToken)
        {
            qs += "&status=" + Uri.EscapeDataString(statusToken);
        }

        if (query.MinDurationUs is { } minUs)
        {
            qs += "&minDurationUs=" + minUs.ToString(CultureInfo.InvariantCulture);
        }

        if (query.MaxDurationUs is { } maxUs)
        {
            qs += "&maxDurationUs=" + maxUs.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppTracePeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} app trace reads to the node were waiting",
                started);
        }

        try
        {
            var outcome = await SendListAsync(peer, $"{ListPath}?{qs}", cancellationToken, linked.Token).ConfigureAwait(false);
            var failed = outcome switch
            {
                AppTracePartialListResponse => false,
                AppTracePeerUnreachable => !shared || !timeout.IsCancellationRequested,
                AppTracePeerRejected => false,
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

    public async ValueTask<AppTracePeerGetOutcome> FetchTraceAsync(
        PeerDescriptor peer,
        string projectId,
        string traceId,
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

            return new AppTracePeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started);
        }

        var shared = budget < AppTraceConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var qs = $"project={Uri.EscapeDataString(projectId)}&traceId={Uri.EscapeDataString(traceId)}";

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppTracePeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} app trace reads to the node were waiting",
                started);
        }

        try
        {
            var outcome = await SendGetAsync(peer, $"{GetPath}?{qs}", cancellationToken, linked.Token).ConfigureAwait(false);
            var failed = outcome switch
            {
                AppTracePartialGetResponse => false,
                AppTracePeerUnreachable => !shared || !timeout.IsCancellationRequested,
                AppTracePeerRejected => false,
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

    public async ValueTask<AppTraceProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(AppTraceConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{ListPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new AppTracePeerReady(peer.Node),
                HttpStatusCode.NotFound => new AppTracePeerRejected(peer.Node, (int)response.StatusCode, "the peer does not serve app traces", started),
                var other => new AppTracePeerRejected(peer.Node, (int)other, $"the peer answered {(int)other} to the app trace probe", started),
            };
        }
        catch (HttpRequestException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppTracePeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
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
                AppTracePeerReady => null,
                AppTracePeerUnreachable => RetryAt(),
                AppTracePeerRejected => null,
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

    private async ValueTask<AppTracePeerListOutcome> SendListAsync(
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
                return new AppTracePeerRejected(peer.Node, (int)response.StatusCode, $"the peer answered {(int)response.StatusCode}", started);
            }

            var body = await response.Content.ReadFromJsonAsync<AppTracePartialListResponse>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? new AppTracePeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started)
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new AppTracePeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new AppTracePeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private async ValueTask<AppTracePeerGetOutcome> SendGetAsync(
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
                return new AppTracePeerRejected(peer.Node, (int)response.StatusCode, $"the peer answered {(int)response.StatusCode}", started);
            }

            var body = await response.Content.ReadFromJsonAsync<AppTracePartialGetResponse>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? new AppTracePeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started)
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new AppTracePeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new AppTracePeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new AppTracePeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url.TrimEnd('/')}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }

    [LoggerMessage(EventId = 7510, Level = LogLevel.Warning, Message = "App trace probe of peer {Peer} failed unexpectedly")]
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
