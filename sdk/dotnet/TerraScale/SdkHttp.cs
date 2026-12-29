using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TerraScale;

internal static class SdkPath
{
    private const string EscapedBackslash = "%5C";

    private const string EscapedNul = "%00";

    private static readonly SearchValues<char> s_unreserved = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~");

    public static string Segment(string? value)
    {
        if (value is not { Length: > 0 } text)
        {
            return string.Empty;
        }
        return text.AsSpan().ContainsAnyExcept(s_unreserved) ? Uri.EscapeDataString(text) : text;
    }

    private const string EscapedSlash = "%2F";

    public static string Key(string? key)
    {
        var trimmed = key.AsSpan().TrimStart('/');
        return trimmed.IsEmpty ? string.Empty : Uri.EscapeDataString(trimmed).Replace(EscapedSlash, "/", StringComparison.Ordinal);
    }

    public static ApiFailure? Validate(string path)
    {
        var route = path.AsSpan();
        var query = route.IndexOf('?');
        if (query >= 0)
        {
            route = route[..query];
        }
        var hasPercent = route.IndexOf('%') >= 0;
        if (!hasPercent)
        {
            while (true)
            {
                var slash = route.IndexOf('/');
                var segment = slash >= 0 ? route[..slash] : route;
                if (segment.IsEmpty)
                {
                    return Invalid("Request paths must not contain empty segments (check for empty ids, names or keys).");
                }
                if (segment.Length <= 2 && (segment is "." or ".."))
                {
                    return Invalid("Request paths must not contain '.' or '..' segments.");
                }
                if (slash < 0)
                {
                    return null;
                }
                route = route[(slash + 1)..];
            }
        }
        foreach (var range in route.Split('/'))
        {
            var segment = route[range];
            if (segment.IsEmpty)
            {
                return Invalid("Request paths must not contain empty segments (check for empty ids, names or keys).");
            }
            if (segment is "." or "..")
            {
                return Invalid("Request paths must not contain '.' or '..' segments.");
            }
            if (segment.Contains(EscapedBackslash, StringComparison.OrdinalIgnoreCase) || segment.Contains(EscapedNul, StringComparison.Ordinal))
            {
                return Invalid("Request path segments must not contain backslashes or NUL characters.");
            }
        }
        return null;
    }

    private static ValidationFailed Invalid(string message) => new(ApiErrorCodes.ValidationError, message);

    public static string List(IEnumerable<string> values) => string.Join(',', values.Select(Uri.EscapeDataString));

    public static string? Join(IEnumerable<string>? values) =>
        values?.Where(static value => value is { Length: > 0 }).ToArray() is { Length: > 0 } items ? string.Join(',', items) : null;

    public static string WithQuery(string path, params ReadOnlySpan<(string Name, string? Value)> parameters)
    {
        StringBuilder? builder = null;
        foreach (var (name, value) in parameters)
        {
            if (value is not { Length: > 0 } text)
            {
                continue;
            }
            if (builder is null)
            {
                builder = new StringBuilder(path.Length + 64).Append(path).Append('?');
            }
            else
            {
                builder.Append('&');
            }
            builder.Append(name.AsSpan().ContainsAnyExcept(s_unreserved) ? Uri.EscapeDataString(name) : name)
                .Append('=')
                .Append(text.AsSpan().ContainsAnyExcept(s_unreserved) ? Uri.EscapeDataString(text) : text);
        }
        return builder?.ToString() ?? path;
    }
}

internal sealed class PooledJsonContent : HttpContent
{
    private static readonly MediaTypeHeaderValue JsonContentType = new(SdkTransport.JsonMediaType);

    private readonly PooledBufferWriter _buffer;
    private int _references = 1;
    private int _disposed;

    public PooledJsonContent(PooledBufferWriter buffer)
    {
        _buffer = buffer;
        Headers.ContentType = JsonContentType;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var payload = Acquire();
        try
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var payload = Acquire();
        try
        {
            stream.Write(payload.Span);
        }
        finally
        {
            Release();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _buffer.WrittenCount;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release();
        }
        base.Dispose(disposing);
    }

    private ReadOnlyMemory<byte> Acquire()
    {
        var current = Volatile.Read(ref _references);
        while (true)
        {
            ObjectDisposedException.ThrowIf(current == 0, this);
            var observed = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (observed == current)
            {
                return _buffer.WrittenMemory;
            }
            current = observed;
        }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            _buffer.Dispose();
        }
    }
}

internal sealed class SdkHttpLease(HttpClient httpClient, bool ownsHttpClient) : IDisposable
{
    private int _references = 1;

    public HttpClient HttpClient { get; } = httpClient;

    public QueueBatcherPool QueueBatchers { get; } = new();

    public SdkHttpLease Acquire()
    {
        var current = Volatile.Read(ref _references);
        while (true)
        {
            ObjectDisposedException.ThrowIf(current == 0, this);
            var observed = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (observed == current)
            {
                return this;
            }
            current = observed;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            QueueBatchers.Close();
            if (ownsHttpClient)
            {
                HttpClient.Dispose();
            }
        }
    }
}

internal sealed class SdkSession(
    string? token,
    BookmarkTracker bookmarks,
    IReadOnlyList<KeyValuePair<string, string>> headers,
    bool forwardBookmarks,
    SdkTokenSource? tokens,
    AffinityTracker affinity,
    EdgeReadTokenCache? readTokens = null,
    bool exclusiveToken = false)
{
    private sealed class CachedBearer(string token, AuthenticationHeaderValue header)
    {
        public string Token { get; } = token;

        public AuthenticationHeaderValue Header { get; } = header;
    }

    private string? _token = token;
    private string _credentialKey = QueueBatcherPool.ComputeCredentialKey(token, headers);
    private CachedBearer? _cachedBearer = token is { Length: > 0 } ? new CachedBearer(token, new AuthenticationHeaderValue("Bearer", token)) : null;
    private CachedBearer? _cachedAltBearer;

    public string CredentialKey => Volatile.Read(ref _credentialKey);

    public string? Token
    {
        get => Volatile.Read(ref _token);
        set
        {
            Volatile.Write(ref _token, value);
            Volatile.Write(ref _credentialKey, QueueBatcherPool.ComputeCredentialKey(value, Headers));
            Volatile.Write(ref _cachedBearer, value is { Length: > 0 } ? new CachedBearer(value, new AuthenticationHeaderValue("Bearer", value)) : null);
            ReadTokens.Clear();
        }
    }

    public AuthenticationHeaderValue BearerHeader(string bearer)
    {
        var primary = Volatile.Read(ref _cachedBearer);
        if (primary is not null && (ReferenceEquals(primary.Token, bearer) || string.Equals(primary.Token, bearer, StringComparison.Ordinal)))
        {
            return primary.Header;
        }
        var alt = Volatile.Read(ref _cachedAltBearer);
        if (alt is not null && (ReferenceEquals(alt.Token, bearer) || string.Equals(alt.Token, bearer, StringComparison.Ordinal)))
        {
            return alt.Header;
        }
        var created = new CachedBearer(bearer, new AuthenticationHeaderValue("Bearer", bearer));
        if (string.Equals(bearer, Volatile.Read(ref _token), StringComparison.Ordinal))
        {
            Volatile.Write(ref _cachedBearer, created);
        }
        else
        {
            Volatile.Write(ref _cachedAltBearer, created);
        }
        return created.Header;
    }

    public BookmarkTracker Bookmarks { get; } = bookmarks;

    public AffinityTracker Affinity { get; } = affinity;

    public EdgeReadTokenCache ReadTokens { get; } = readTokens ?? new EdgeReadTokenCache();

    public bool ExclusiveToken { get; } = exclusiveToken;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = headers;

    public bool ForwardBookmarks { get; } = forwardBookmarks;

    public SdkTokenSource? Tokens { get; } = tokens;

    public SdkSession WithToken(string? next) =>
        new(next, new BookmarkTracker(Bookmarks.Current), Headers, ForwardBookmarks, null, new AffinityTracker(Affinity.Snapshot), new EdgeReadTokenCache(), exclusiveToken: true);

    public SdkSession WithHeaders(IEnumerable<KeyValuePair<string, string>> extra)
    {
        ArgumentNullException.ThrowIfNull(extra);
        var merged = new List<KeyValuePair<string, string>>(Headers);
        var hasAuthHeader = false;
        foreach (var header in extra)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(header.Key);
            ArgumentNullException.ThrowIfNull(header.Value);
            if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                hasAuthHeader = true;
            }
            merged.RemoveAll(existing => string.Equals(existing.Key, header.Key, StringComparison.OrdinalIgnoreCase));
            merged.Add(header);
        }
        return new SdkSession(
            Token,
            new BookmarkTracker(Bookmarks.Current),
            merged.AsReadOnly(),
            ForwardBookmarks,
            Tokens,
            new AffinityTracker(Affinity.Snapshot),
            hasAuthHeader ? new EdgeReadTokenCache() : ReadTokens,
            ExclusiveToken);
    }
}
