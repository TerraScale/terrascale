using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorPeerClient : IDisposable
{
    public const string PartialPath = "internal/hosting/errors/partial";
    public const string ProbeQuery = "probe";
    public const int MaxCallsPerPeer = 4;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AppErrorPeerClient> _logger;
    private readonly ConcurrentDictionary<string, PeerGate> _gates = new(StringComparer.Ordinal);

    public AppErrorPeerClient(
        ReplicationConfig replication,
        TimeProvider timeProvider,
        ILogger<AppErrorPeerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _replication = replication;
        _timeProvider = timeProvider;
        _logger = logger;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: AppErrorConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public ValueTask<AppErrorPartialOutcome> FetchSummaryAsync(
        PeerDescriptor peer,
        AppKey key,
        string range,
        TimeSpan budget,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&kind=summary&range={Uri.EscapeDataString(range)}");
        if (tenantId is not null)
        {
            query += "&tenantId=" + Uri.EscapeDataString(tenantId);
        }

        return FetchCoreAsync<AppErrorPartialResponse, AppErrorPartialOutcome>(
            peer,
            $"{PartialPath}?{query}",
            budget,
            static body => body,
            static u => u,
            static r => r,
            cancellationToken);
    }

    public ValueTask<AppErrorPartialDetailOutcome> FetchDetailAsync(
        PeerDescriptor peer,
        AppKey key,
        string fingerprint,
        string range,
        int limit,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&kind=detail&issue={Uri.EscapeDataString(fingerprint)}&range={Uri.EscapeDataString(range)}&limit={limit}");
        return FetchCoreAsync<AppErrorPartialDetailResponse, AppErrorPartialDetailOutcome>(
            peer,
            $"{PartialPath}?{query}",
            budget,
            static body => body,
            static u => u,
            static r => r,
            cancellationToken);
    }

    public ValueTask<AppErrorPartialSpikeOutcome> FetchSpikeAsync(
        PeerDescriptor peer,
        AppKey key,
        long recentSinceEpoch,
        long baselineSinceEpoch,
        long baselineEndEpoch,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&kind=spike&since={recentSinceEpoch}&baselineFrom={baselineSinceEpoch}&baselineTo={baselineEndEpoch}");
        return FetchCoreAsync<AppErrorPartialSpikeResponse, AppErrorPartialSpikeOutcome>(
            peer,
            $"{PartialPath}?{query}",
            budget,
            static body => body,
            static u => u,
            static r => r,
            cancellationToken);
    }

    public async ValueTask<AppErrorProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(AppErrorConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{PartialPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new AppErrorPeerReady(peer.Node),
                HttpStatusCode.NotFound => new AppErrorPeerRejected(peer.Node, (int)response.StatusCode, "the peer does not serve app errors", started),
                var other => new AppErrorPeerRejected(peer.Node, (int)other, $"the peer answered {(int)other} to the app errors probe", started),
            };
        }
        catch (HttpRequestException ex)
        {
            return new AppErrorPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppErrorPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (IOException ex)
        {
            return new AppErrorPeerUnreachable(peer.Node, ex.Message, started);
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

    private async ValueTask<TOutcome> FetchCoreAsync<TBody, TOutcome>(
        PeerDescriptor peer,
        string path,
        TimeSpan budget,
        Func<TBody, TOutcome> ok,
        Func<AppErrorPeerUnreachable, TOutcome> unreachable,
        Func<AppErrorPeerRejected, TOutcome> rejected,
        CancellationToken cancellationToken)
        where TBody : class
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

            return unreachable(new AppErrorPeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started));
        }

        var shared = budget < AppErrorConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return unreachable(new AppErrorPeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} app error reads to the node were waiting",
                started));
        }

        try
        {
            var (body, unreach, rej) = await SendAsync<TBody>(peer, path, cancellationToken, linked.Token).ConfigureAwait(false);
            if (body is not null)
            {
                return ok(body);
            }

            if (unreach is not null)
            {
                if (!shared || !timeout.IsCancellationRequested)
                {
                    gate.Close(RetryAt());
                }

                return unreachable(unreach);
            }

            return rejected(rej!);
        }
        finally
        {
            gate.Slots.Release();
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
                AppErrorPeerReady => null,
                AppErrorPeerUnreachable => RetryAt(),
                AppErrorPeerRejected => null,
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

    private async ValueTask<(TBody? Body, AppErrorPeerUnreachable? Unreachable, AppErrorPeerRejected? Rejected)> SendAsync<TBody>(
        PeerDescriptor peer,
        string path,
        CancellationToken caller,
        CancellationToken deadline)
        where TBody : class
    {
        var started = _timeProvider.GetTimestamp();
        try
        {
            using var message = Request(peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, deadline).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null, new AppErrorPeerRejected(peer.Node, (int)response.StatusCode, $"the peer answered {(int)response.StatusCode}", started));
            }

            var body = await response.Content.ReadFromJsonAsync<TBody>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? (null, null, new AppErrorPeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started))
                : (body, null, null);
        }
        catch (HttpRequestException ex)
        {
            return (null, new AppErrorPeerUnreachable(peer.Node, ex.Message, started), null);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return (null, new AppErrorPeerUnreachable(peer.Node, "the peer did not answer in time", started), null);
        }
        catch (JsonException ex)
        {
            return (null, null, new AppErrorPeerRejected(peer.Node, 0, ex.Message, started));
        }
        catch (IOException ex)
        {
            return (null, new AppErrorPeerUnreachable(peer.Node, ex.Message, started), null);
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url.TrimEnd('/')}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }

    [LoggerMessage(EventId = 7490, Level = LogLevel.Warning, Message = "App errors probe of peer {Peer} failed unexpectedly")]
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
