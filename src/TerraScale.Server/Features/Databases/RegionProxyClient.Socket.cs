using System.Net.WebSockets;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Databases;

public sealed partial class RegionProxyClient
{
    private async ValueTask<RegionProxyOutcome> ForwardSocketAsync(HttpContext context, Uri target, IReadOnlyList<string> regions, CancellationToken ct)
    {
        using var upstream = new ClientWebSocket();
        upstream.Options.CollectHttpResponseDetails = true;
        foreach (var name in new[] { "Authorization", "Cookie", "Origin", "Sec-Fetch-Site", "Referer" })
        {
            if (context.Request.Headers.TryGetValue(name, out var value))
            {
                upstream.Options.SetRequestHeader(name, value.ToString());
            }
        }
        upstream.Options.SetRequestHeader(DatabaseRegions.RegionHopHeader, "1");
        upstream.Options.SetRequestHeader(PeerAuth.HeaderName, _config.PeerSecretValue);
        upstream.Options.SetRequestHeader(PeerAuth.NodeHeaderName, _config.NodeId);
        var url = new UriBuilder(target) { Scheme = target.Scheme == "https" ? "wss" : "ws" };
        try
        {
            await upstream.ConnectAsync(url.Uri, _http, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            var status = (int)upstream.HttpStatusCode;
            if (status is >= 400 and < 500)
            {
                context.Response.StatusCode = status;
                return new RegionProxied(status);
            }
            return new RegionProxyTransportFailed("The channel host is unavailable.", Connected: false);
        }

        context.Response.Headers[DatabaseRegions.RegionsHeader] = DatabaseRegions.FormatHeader(regions);
        using var downstream = await context.WebSockets.AcceptWebSocketAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var incoming = CopyFramesAsync(downstream, upstream, stop.Token);
        var outgoing = CopyFramesAsync(upstream, downstream, stop.Token);
        await Task.WhenAny(incoming, outgoing);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await Task.WhenAll(incoming, outgoing);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            downstream.Abort();
            upstream.Abort();
        }
        return new RegionProxied(StatusCodes.Status101SwitchingProtocols);
    }

    private static async Task CopyFramesAsync(WebSocket source, WebSocket target, CancellationToken ct)
    {
        Memory<byte> buffer = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            var frame = await source.ReceiveAsync(buffer, ct);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await target.CloseOutputAsync(source.CloseStatus ?? WebSocketCloseStatus.NormalClosure, source.CloseStatusDescription, ct);
                return;
            }
            await target.SendAsync(buffer[..frame.Count], frame.MessageType, frame.EndOfMessage, ct);
        }
    }
}
