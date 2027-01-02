using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

internal sealed class StrongPeerClient(ReplicationConfig config, TimeProvider time) : IDisposable
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TakeOverTimeout = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(2);

    private const long BytesPerSecondFloor = 1024 * 1024;
    private static readonly TimeSpan AppendAttempt = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan AppendBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RefusedBudget = TimeSpan.FromSeconds(1);

    private readonly HttpClient _http = InternalPeerHttpFactory.CreateClient(connectTimeout: TimeSpan.FromSeconds(1));

    public async ValueTask<StrongAppendOutcome> AppendAsync(PeerDescriptor peer, StrongAppendRequest request, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(request, ServerJson.Options);
        var extra = TimeSpan.FromSeconds((double)body.Length / BytesPerSecondFloor);
        var startedAt = time.GetTimestamp();
        var mayHaveArrived = false;
        while (true)
        {
            using var timer = new CancellationTokenSource(AppendAttempt + extra, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
            try
            {
                using var message = Message(HttpMethod.Post, peer, "append", body);
                using var response = await _http.SendAsync(message, linked.Token).ConfigureAwait(false);
                var answer = await ReadAsync<StrongPeerAnswer>(response, linked.Token).ConfigureAwait(false);
                if (answer is { Ok: true })
                {
                    return new StrongAppendAccepted();
                }

                if (answer is not null)
                {
                    return mayHaveArrived ? new StrongAppendUnknown() : new StrongAppendRejected(answer.Reason);
                }

                mayHaveArrived |= (int)response.StatusCode >= 500;
            }
            catch (HttpRequestException ex)
            {
                mayHaveArrived |= ex.HttpRequestError is not (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException)
            {
                mayHaveArrived = true;
            }

            if (cancellationToken.IsCancellationRequested || time.GetElapsedTime(startedAt) >= (mayHaveArrived ? AppendBudget + extra : RefusedBudget))
            {
                return mayHaveArrived ? new StrongAppendUnknown() : new StrongAppendUnsent();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), time, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async ValueTask<StrongPeerAnswer?> PostAsync<TRequest>(PeerDescriptor peer, string route, TRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Post, peer, route, JsonSerializer.SerializeToUtf8Bytes(request, ServerJson.Options));
        return await SendAsync<StrongPeerAnswer>(message, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<StrongPing?> PingAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Get, peer, "ping", null);
        return await SendAsync<StrongPing>(message, ProbeTimeout, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<StrongProbeOutcome> ProbeAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Get, peer, "ping", null);
        using var timer = new CancellationTokenSource(ProbeTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var response = await _http.SendAsync(message, linked.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return await response.Content.ReadFromJsonAsync<ReplicationError>(ServerJson.Options, linked.Token).ConfigureAwait(false) is { Code: PeerAuth.NotAPeerCode }
                    ? new StrongPingRefused()
                    : new StrongPingSilent();
            }

            return await ReadAsync<StrongPing>(response, linked.Token).ConfigureAwait(false) is { } answer ? answer : new StrongPingSilent();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            return new StrongPingSilent();
        }
    }

    public async ValueTask<StrongKnown?> KnownAsync(PeerDescriptor peer, string key, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Get, peer, $"known?key={Uri.EscapeDataString(key)}", null);
        return await SendAsync<StrongKnown>(message, ProbeTimeout, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();

    private async ValueTask<T?> SendAsync<T>(HttpRequestMessage message, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        using var timer = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var response = await _http.SendAsync(message, linked.Token).ConfigureAwait(false);
            return await ReadAsync<T>(response, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            return null;
        }
    }

    private static async ValueTask<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class =>
        response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<T>(ServerJson.Options, cancellationToken).ConfigureAwait(false)
            : null;

    private HttpRequestMessage Message(HttpMethod method, PeerDescriptor peer, string route, byte[]? body)
    {
        var message = new HttpRequestMessage(method, new Uri($"{peer.Url}/internal/strong/{route}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, config.PeerSecretValue);
        message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, config.NodeId);
        message.Headers.TryAddWithoutValidation(PlatformReplication.LayoutHeader, PlatformReplication.LocalLayout);
        if (body is not null)
        {
            message.Content = new ByteArrayContent(body);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return message;
    }
}
