using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed record AppAnalyticsKeyWire(
    string Day,
    string KeyBase64,
    long CreatedAtMs,
    string CreatorNode,
    bool IsOwner);

internal sealed class AppAnalyticsPeerClient : IDisposable
{
    public const string PartialPath = "internal/hosting/analytics/partial";
    public const string FunnelPath = "internal/hosting/analytics/funnel";
    public const string KeyPath = "internal/hosting/analytics/key";
    public const string ProbeQuery = "probe";
    public const int MaxCallsPerPeer = 4;

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _slots = new(StringComparer.Ordinal);

    public AppAnalyticsPeerClient(ReplicationConfig replication, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _replication = replication;
        _timeProvider = timeProvider;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: AppAnalyticsConfig.PeerTimeout,
            maxConnectionsPerServer: MaxCallsPerPeer);
    }

    public async ValueTask<AppAnalyticsPartialOutcome> FetchPartialAsync(
        PeerDescriptor peer,
        AppKey key,
        AppAnalyticsWindow window,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var query = $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&from={Uri.EscapeDataString(window.StartDay)}&to={Uri.EscapeDataString(window.EndDay)}";
        var slots = _slots.GetOrAdd(peer.Node, static _ => new SemaphoreSlim(MaxCallsPerPeer, MaxCallsPerPeer));
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            await slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, "Peer read slots exhausted.");
        }

        try
        {
            using var message = Request(peer, $"{PartialPath}?{query}");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AppAnalyticsPeerRejected(peer.Node, (int)response.StatusCode, $"Peer answered {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadFromJsonAsync<AppAnalyticsPartialResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            return body is null
                ? new AppAnalyticsPeerRejected(peer.Node, (int)response.StatusCode, "Peer sent an empty body.")
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, "Peer did not answer in time.");
        }
        catch (JsonException ex)
        {
            return new AppAnalyticsPeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
        finally
        {
            slots.Release();
        }
    }

    public async ValueTask<AppAnalyticsFunnelPartialOutcome> FetchFunnelAsync(
        PeerDescriptor peer,
        AppKey key,
        string day,
        IReadOnlyList<AppAnalyticsFunnelStepInput> steps,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var encodedSteps = AppAnalyticsFunnels.EncodeSteps(steps);
        var query = $"project={Uri.EscapeDataString(key.ProjectId)}&app={Uri.EscapeDataString(key.Name)}&day={Uri.EscapeDataString(day)}&steps={Uri.EscapeDataString(encodedSteps)}";
        var slots = _slots.GetOrAdd(peer.Node, static _ => new SemaphoreSlim(MaxCallsPerPeer, MaxCallsPerPeer));
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        try
        {
            await slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, "Peer funnel slots exhausted.");
        }

        try
        {
            using var message = Request(peer, $"{FunnelPath}?{query}");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AppAnalyticsPeerRejected(peer.Node, (int)response.StatusCode, $"Peer answered {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadFromJsonAsync<AppAnalyticsFunnelPartialResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            return body is null
                ? new AppAnalyticsPeerRejected(peer.Node, (int)response.StatusCode, "Peer sent an empty body.")
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, "Peer did not answer in time.");
        }
        catch (JsonException ex)
        {
            return new AppAnalyticsPeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
        finally
        {
            slots.Release();
        }
    }

    public async ValueTask<AppAnalyticsProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(AppAnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{PartialPath}?{ProbeQuery}=1");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => new AppAnalyticsPeerReady(peer.Node),
                var other => new AppAnalyticsPeerRejected(peer.Node, (int)other, $"Peer answered {(int)other}."),
            };
        }
        catch (HttpRequestException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, "Peer did not answer in time.");
        }
        catch (IOException ex)
        {
            return new AppAnalyticsPeerUnreachable(peer.Node, ex.Message);
        }
    }

    public async ValueTask<AppAnalyticsKeyOffer?> FetchKeyFromPeersAsync(
        string day,
        IReadOnlyList<PeerDescriptor> orderedPeers,
        CancellationToken cancellationToken)
    {
        AppAnalyticsKeyOffer? best = null;
        for (var i = 0; i < orderedPeers.Count; i++)
        {
            var peer = orderedPeers[i];
            var candidate = await FetchKeyFromPeerAsync(peer, day, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
            {
                continue;
            }

            if (best is null || AppAnalyticsKeyStore.OfferWins(candidate, best))
            {
                if (best is not null)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(best.Key);
                }

                best = candidate;
                if (best.IsOwner)
                {
                    break;
                }
            }
            else
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(candidate.Key);
            }
        }

        return best;
    }

    public async ValueTask AnnounceKeyToPeersAsync(
        AppAnalyticsKeyOffer offer,
        IReadOnlyList<PeerDescriptor> peers,
        CancellationToken cancellationToken)
    {
        var wire = new AppAnalyticsKeyWire(
            offer.Day,
            CryptoService.Base64UrlEncode(offer.Key),
            offer.CreatedAtMs,
            offer.CreatorNode,
            offer.IsOwner);
        var tasks = new List<Task>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            tasks.Add(PostKeyToPeerAsync(peers[i], wire, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async ValueTask<AppAnalyticsKeyOffer?> FetchKeyFromPeerAsync(
        PeerDescriptor peer,
        string day,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(AppAnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = Request(peer, $"{KeyPath}?day={Uri.EscapeDataString(day)}");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            var wire = await response.Content.ReadFromJsonAsync<AppAnalyticsKeyWire>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            if (wire is null
                || !string.Equals(wire.Day, day, StringComparison.Ordinal)
                || !CryptoService.TryBase64UrlDecode(wire.KeyBase64, out var keyBytes)
                || keyBytes.Length != AppAnalyticsKeyStore.KeySize
                || string.IsNullOrWhiteSpace(wire.CreatorNode))
            {
                return null;
            }

            return new AppAnalyticsKeyOffer(wire.Day, keyBytes, wire.CreatedAtMs, wire.CreatorNode, wire.IsOwner);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async Task PostKeyToPeerAsync(PeerDescriptor peer, AppAnalyticsKeyWire wire, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(AppAnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url.TrimEnd('/')}/{KeyPath}", UriKind.Absolute));
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            message.Content = JsonContent.Create(wire, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var slot in _slots.Values)
        {
            slot.Dispose();
        }
    }

    private HttpRequestMessage Request(PeerDescriptor peer, string path)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url.TrimEnd('/')}/{path}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        return message;
    }
}
