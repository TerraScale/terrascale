using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _inflight = new();
    private readonly Task _loop;
    private int _deliveries;
    private int _duplicates;
    private int _verified;
    private volatile string _secret = string.Empty;

    private WebhookReceiver(HttpListener listener, string url)
    {
        _listener = listener;
        Url = url;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string Url { get; }

    public string Secret
    {
        get => _secret;
        set => _secret = value;
    }

    public ConcurrentDictionary<string, (long At, bool Verified)> Received { get; } = new(StringComparer.Ordinal);

    public int Deliveries => Volatile.Read(ref _deliveries);

    public int Duplicates => Volatile.Read(ref _duplicates);

    public int Verified => Volatile.Read(ref _verified);

    public static WebhookReceiver Start()
    {
        var port = FreePort();
        var prefix = $"http://127.0.0.1:{port}/hook/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        return new WebhookReceiver(listener, prefix);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException ex) when (_cts.IsCancellationRequested || !_listener.IsListening)
            {
                Emitter.Log($"    webhook receiver stopped: {ex.Message}");
                break;
            }
            catch (HttpListenerException ex)
            {
                Emitter.Log($"    webhook accept error {ex.ErrorCode}: {ex.Message}");
                continue;
            }
            var handler = Task.Run(() => HandleRequestAsync(ctx));
            _inflight.TryAdd(handler, 0);
            _ = handler.ContinueWith(t => _inflight.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            using var ms = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms, _cts.Token);
            var body = ms.ToArray();
            var at = Stopwatch.GetTimestamp();
            var secret = Secret;
            var verified = secret.Length > 0
                && Ok.WebhookVerified(WebhookSignature.Verify(secret, ctx.Request.Headers[WebhookSignature.HeaderName], body, TimeSpan.FromSeconds(300)));
            if (TryExtractMarker(body) is { Length: > 0 } marker)
            {
                Interlocked.Increment(ref _deliveries);
                if (Received.TryAdd(marker, (at, verified)))
                {
                    if (verified)
                    {
                        Interlocked.Increment(ref _verified);
                    }
                }
                else
                {
                    Interlocked.Increment(ref _duplicates);
                }
            }
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or HttpListenerException or OperationCanceledException)
        {
            Emitter.Log($"    webhook request dropped: {ex.GetType().Name}: {ex.Message}");
            ctx.Response.Abort();
        }
    }

    private static string? TryExtractMarker(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (data.TryGetProperty("document", out var document) && document.ValueKind == JsonValueKind.Object)
            {
                if (StringProp(document, "marker") is { } direct)
                {
                    return direct;
                }
                if (document.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object && StringProp(nested, "marker") is { } inner)
                {
                    return inner;
                }
            }
            if (data.TryGetProperty("data", out var payload) && payload.ValueKind == JsonValueKind.Object)
            {
                return StringProp(payload, "marker");
            }
            return null;
        }
        catch (JsonException ex)
        {
            Emitter.Log($"    webhook body is not JSON: {ex.Message}");
            return null;
        }
    }

    private static string? StringProp(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        await Task.WhenAll(_inflight.Keys);
        _listener.Close();
        _cts.Dispose();
    }
}
