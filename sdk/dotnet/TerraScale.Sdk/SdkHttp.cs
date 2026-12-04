namespace TerraScale.Sdk;

internal static class SdkPath
{
    private const string EscapedBackslash = "%5C";

    private const string EscapedNul = "%00";

    public static string Segment(string? value) => value is { Length: > 0 } text ? Uri.EscapeDataString(text) : string.Empty;

    public static string Key(string? key)
    {
        var trimmed = key?.TrimStart('/') ?? string.Empty;
        return trimmed.Length == 0 ? string.Empty : string.Join('/', trimmed.Split('/').Select(Uri.EscapeDataString));
    }

    public static ApiFailure? Validate(string path)
    {
        var query = path.IndexOf('?', StringComparison.Ordinal);
        var route = query >= 0 ? path[..query] : path;
        foreach (var segment in route.Split('/'))
        {
            if (segment.Length == 0)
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
        var parts = new List<string>(parameters.Length);
        foreach (var (name, value) in parameters)
        {
            if (value is { Length: > 0 } text)
            {
                parts.Add($"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(text)}");
            }
        }
        return parts.Count == 0 ? path : $"{path}?{string.Join('&', parts)}";
    }
}

internal sealed class SdkHttpLease(HttpClient httpClient, bool ownsHttpClient) : IDisposable
{
    private int _references = 1;

    public HttpClient HttpClient { get; } = httpClient;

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
        if (Interlocked.Decrement(ref _references) == 0 && ownsHttpClient)
        {
            HttpClient.Dispose();
        }
    }
}

internal sealed class SdkSession(
    string? token,
    BookmarkTracker bookmarks,
    IReadOnlyList<KeyValuePair<string, string>> headers,
    bool forwardBookmarks)
{
    private string? _token = token;

    public string? Token
    {
        get => Volatile.Read(ref _token);
        set => Volatile.Write(ref _token, value);
    }

    public BookmarkTracker Bookmarks { get; } = bookmarks;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = headers;

    public bool ForwardBookmarks { get; } = forwardBookmarks;

    public SdkSession WithToken(string? next) =>
        new(next, new BookmarkTracker(Bookmarks.Current), Headers, ForwardBookmarks);

    public SdkSession WithHeaders(IEnumerable<KeyValuePair<string, string>> extra)
    {
        ArgumentNullException.ThrowIfNull(extra);
        var merged = new List<KeyValuePair<string, string>>(Headers);
        foreach (var header in extra)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(header.Key);
            ArgumentNullException.ThrowIfNull(header.Value);
            merged.RemoveAll(existing => string.Equals(existing.Key, header.Key, StringComparison.OrdinalIgnoreCase));
            merged.Add(header);
        }
        return new SdkSession(Token, new BookmarkTracker(Bookmarks.Current), merged.AsReadOnly(), ForwardBookmarks);
    }
}
