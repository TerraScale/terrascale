using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.AppHost;

internal sealed record ProofRequest(
    JsonNode? Json = null,
    byte[]? Raw = null,
    string? ContentType = null,
    string? Bookmark = null,
    bool PeerSecret = false,
    string? AcceptEncoding = null,
    bool Authenticated = true);

internal sealed record ProofResponse(
    string Node,
    int Status,
    byte[] Body,
    JsonElement? Json,
    string? Bookmark,
    string? ContentEncoding,
    double ElapsedMs,
    string? Error)
{
    public string Text => Error ?? Encoding.UTF8.GetString(Body);

    public string Describe() => $"{Node} HTTP {Status} {(Text.Length > 300 ? Text[..300] : Text)}";
}

internal sealed class ProofClient : IDisposable
{
    public const string PeerSecretHeader = "X-TerraScale-Peer-Secret";
    public const string BookmarkHeader = "X-TerraScale-Bookmark";

    private readonly HttpClient _http;
    private readonly string _peerSecret;
    private readonly TimeProvider _timeProvider;

    public ProofClient(string peerSecret, TimeProvider timeProvider)
    {
        _peerSecret = peerSecret;
        _timeProvider = timeProvider;
        _http = new HttpClient(
            new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                MaxConnectionsPerServer = 512,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(3),
            },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public string? Token { get; set; }

    public Task<ProofResponse> GetAsync(RegionNode node, string path, CancellationToken cancellationToken, ProofRequest? request = null) =>
        SendAsync(node, HttpMethod.Get, path, request ?? new ProofRequest(), cancellationToken);

    public Task<ProofResponse> PostAsync(RegionNode node, string path, JsonNode json, CancellationToken cancellationToken, string? bookmark = null) =>
        SendAsync(node, HttpMethod.Post, path, new ProofRequest(Json: json, Bookmark: bookmark), cancellationToken);

    public Task<ProofResponse> PatchAsync(RegionNode node, string path, JsonNode json, CancellationToken cancellationToken) =>
        SendAsync(node, HttpMethod.Patch, path, new ProofRequest(Json: json), cancellationToken);

    public async Task<ProofResponse> SendAsync(
        RegionNode node,
        HttpMethod method,
        string path,
        ProofRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, new Uri(node.ApiUrl, path));
        if (request.Authenticated && Token is { } token)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (request.Bookmark is { } bookmark)
        {
            message.Headers.TryAddWithoutValidation(BookmarkHeader, bookmark);
        }

        if (request.PeerSecret)
        {
            message.Headers.TryAddWithoutValidation(PeerSecretHeader, _peerSecret);
        }

        if (request.AcceptEncoding is { } encoding)
        {
            message.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
        }

        if (request.Json is { } json)
        {
            message.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        }
        else if (request.Raw is { } raw)
        {
            message.Content = new ByteArrayContent(raw);
            message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.ContentType ?? "application/octet-stream");
        }

        var started = _timeProvider.GetTimestamp();
        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var elapsed = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            var bookmarkOut = response.Headers.TryGetValues(BookmarkHeader, out var values) ? values.FirstOrDefault() : null;
            var contentEncoding = response.Content.Headers.ContentEncoding.FirstOrDefault();
            var isJson = response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
            return new ProofResponse(node.Node, (int)response.StatusCode, body, isJson && contentEncoding is null ? ParseJson(body) : null, bookmarkOut, contentEncoding, elapsed, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Failed(node, started, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(node, started, "Request timed out.");
        }
    }

    public void Dispose() => _http.Dispose();

    private ProofResponse Failed(RegionNode node, long started, string error) =>
        new(node.Node, 0, [], null, null, null, _timeProvider.GetElapsedTime(started).TotalMilliseconds, error);

    private static JsonElement? ParseJson(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal static class Json
{
    public static string? Str(JsonElement? element, params string[] path) =>
        Walk(element, path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static long? Long(JsonElement? element, params string[] path) =>
        Walk(element, path) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    public static double? Double(JsonElement? element, params string[] path) =>
        Walk(element, path) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;

    public static IReadOnlyList<JsonElement> Array(JsonElement? element, params string[] path) =>
        Walk(element, path) is { ValueKind: JsonValueKind.Array } value ? [.. value.EnumerateArray()] : [];

    public static JsonElement? Walk(JsonElement? element, params string[] path)
    {
        if (element is not { } current)
        {
            return null;
        }

        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
            {
                return null;
            }

            current = next;
        }

        return current;
    }
}
