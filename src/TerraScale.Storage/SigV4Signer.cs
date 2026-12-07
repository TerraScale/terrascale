using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Storage;

public sealed class SigV4Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";

    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    public const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public const string ContentSha256Header = "x-amz-content-sha256";

    public const string DateHeader = "x-amz-date";

    public const string SecurityTokenHeader = "x-amz-security-token";

    public const long MaxPresignSeconds = 7 * 24 * 60 * 60;

    private const string Service = "s3";

    private const string Terminator = "aws4_request";

    private static readonly HashSet<string> SignedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-type",
        "content-md5",
        "range",
        "if-match",
        "if-none-match",
    };

    private readonly string _accessKey;
    private readonly byte[] _secretKeyBytes;
    private readonly string _region;
    private readonly string _sessionToken;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _keyLock = new();
    private string? _cachedDateStamp;
    private byte[]? _cachedSigningKey;

    public SigV4Signer(string accessKey, string secretKey, string region, TimeProvider timeProvider)
        : this(accessKey, secretKey, region, string.Empty, timeProvider)
    {
    }

    public SigV4Signer(string accessKey, string secretKey, string region, string sessionToken, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessKey);
        ArgumentException.ThrowIfNullOrEmpty(secretKey);
        ArgumentException.ThrowIfNullOrEmpty(region);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _accessKey = accessKey;
        _secretKeyBytes = Encoding.UTF8.GetBytes($"AWS4{secretKey}");
        _region = region;
        _sessionToken = sessionToken ?? string.Empty;
        _timeProvider = timeProvider;
    }

    public void Sign(HttpRequestMessage request, string payloadSha256)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(payloadSha256);
        var uri = request.RequestUri ?? throw new ArgumentException("Request URI is required.", nameof(request));
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("Request URI must be absolute.", nameof(request));
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        request.Headers.Remove("Authorization");
        request.Headers.Remove(DateHeader);
        request.Headers.Remove(ContentSha256Header);
        request.Headers.Remove(SecurityTokenHeader);
        request.Headers.Host = HostHeader(uri);
        request.Headers.TryAddWithoutValidation(DateHeader, amzDate);
        request.Headers.TryAddWithoutValidation(ContentSha256Header, payloadSha256);
        if (_sessionToken.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(SecurityTokenHeader, _sessionToken);
        }

        var headers = CollectHeaders(request);
        var signedHeaders = string.Join(';', headers.Keys);
        var canonicalRequest = BuildCanonicalRequest(
            request.Method.Method,
            CanonicalPath(uri),
            CanonicalQuery(uri),
            headers,
            signedHeaders,
            payloadSha256);
        var scope = $"{dateStamp}/{_region}/{Service}/{Terminator}";
        var signature = ComputeSignature(dateStamp, amzDate, scope, canonicalRequest);
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"{Algorithm} Credential={_accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    public Uri Presign(HttpMethod method, Uri uri, TimeSpan expiresIn)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("URI must be absolute.", nameof(uri));
        }

        var expiresSeconds = (long)Math.Ceiling(expiresIn.TotalSeconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(expiresSeconds, 1, nameof(expiresIn));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expiresSeconds, MaxPresignSeconds, nameof(expiresIn));

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var scope = $"{dateStamp}/{_region}/{Service}/{Terminator}";

        var pairs = ParseQueryPairs(uri.Query);
        pairs.Add(("X-Amz-Algorithm", Algorithm));
        pairs.Add(("X-Amz-Credential", UriEncode($"{_accessKey}/{scope}", false)));
        pairs.Add(("X-Amz-Date", amzDate));
        pairs.Add(("X-Amz-Expires", expiresSeconds.ToString(CultureInfo.InvariantCulture)));
        pairs.Add(("X-Amz-SignedHeaders", "host"));
        if (_sessionToken.Length > 0)
        {
            pairs.Add(("X-Amz-Security-Token", UriEncode(_sessionToken, false)));
        }

        SortQueryPairs(pairs);
        var canonicalQuery = JoinQueryPairs(pairs);
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = HostHeader(uri),
        };
        var canonicalRequest = BuildCanonicalRequest(
            method.Method,
            CanonicalPath(uri),
            canonicalQuery,
            headers,
            "host",
            UnsignedPayload);
        var signature = ComputeSignature(dateStamp, amzDate, scope, canonicalRequest);
        var basePart = uri.GetLeftPart(UriPartial.Path);
        return new Uri($"{basePart}?{canonicalQuery}&X-Amz-Signature={signature}", UriKind.Absolute);
    }

    public static string HexSha256(ReadOnlySpan<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    public static string BuildCanonicalRequest(
        string method,
        string canonicalPath,
        string canonicalQuery,
        SortedDictionary<string, string> headers,
        string signedHeaders,
        string payloadSha256)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var builder = new StringBuilder(512);
        builder.Append(method).Append('\n')
            .Append(canonicalPath).Append('\n')
            .Append(canonicalQuery).Append('\n');
        foreach (var (name, value) in headers)
        {
            builder.Append(name).Append(':').Append(value).Append('\n');
        }

        builder.Append('\n').Append(signedHeaders).Append('\n').Append(payloadSha256);
        return builder.ToString();
    }

    public static string UriEncode(string value, bool keepSlash)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' || (keepSlash && c == '/'))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    public static string CanonicalQuery(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var pairs = ParseQueryPairs(uri.Query);
        if (pairs.Count == 0)
        {
            return string.Empty;
        }

        SortQueryPairs(pairs);
        return JoinQueryPairs(pairs);
    }

    public static string CanonicalPath(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var path = uri.AbsolutePath;
        if (path.Length == 0)
        {
            return "/";
        }

        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = UriEncode(Uri.UnescapeDataString(segments[i]), false);
        }

        return string.Join('/', segments);
    }

    public static string HostHeader(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = HostName(uri);
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string HostName(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
    }

    public static string CollapseWhitespace(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AsSpan().IndexOfAny(' ', '\t') < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var previousSpace = false;
        foreach (var c in value)
        {
            if (c is ' ' or '\t')
            {
                if (!previousSpace)
                {
                    builder.Append(' ');
                }

                previousSpace = true;
                continue;
            }

            builder.Append(c);
            previousSpace = false;
        }

        return builder.ToString();
    }

    private string ComputeSignature(string dateStamp, string amzDate, string scope, string canonicalRequest)
    {
        var stringToSign = $"{Algorithm}\n{amzDate}\n{scope}\n{HexSha256(Encoding.UTF8.GetBytes(canonicalRequest))}";
        return Convert.ToHexStringLower(HMACSHA256.HashData(GetSigningKey(dateStamp), Encoding.UTF8.GetBytes(stringToSign)));
    }

    private byte[] GetSigningKey(string dateStamp)
    {
        lock (_keyLock)
        {
            if (string.Equals(_cachedDateStamp, dateStamp, StringComparison.Ordinal) && _cachedSigningKey is not null)
            {
                return _cachedSigningKey;
            }

            var dateKey = HMACSHA256.HashData(_secretKeyBytes, Encoding.UTF8.GetBytes(dateStamp));
            var regionKey = HMACSHA256.HashData(dateKey, Encoding.UTF8.GetBytes(_region));
            var serviceKey = HMACSHA256.HashData(regionKey, Encoding.UTF8.GetBytes(Service));
            var derived = HMACSHA256.HashData(serviceKey, Encoding.UTF8.GetBytes(Terminator));
            _cachedDateStamp = dateStamp;
            _cachedSigningKey = derived;
            return derived;
        }
    }

    private static List<(string Name, string Value)> ParseQueryPairs(string query)
    {
        var pairs = new List<(string Name, string Value)>();
        if (query.Length <= 1)
        {
            return pairs;
        }

        foreach (var part in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            var name = separator < 0 ? part : part[..separator];
            var value = separator < 0 ? string.Empty : part[(separator + 1)..];
            pairs.Add((UriEncode(Uri.UnescapeDataString(name), false), UriEncode(Uri.UnescapeDataString(value), false)));
        }

        return pairs;
    }

    private static void SortQueryPairs(List<(string Name, string Value)> pairs) =>
        pairs.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Value, right.Value);
        });

    private static string JoinQueryPairs(List<(string Name, string Value)> pairs) =>
        string.Join('&', pairs.Select(static pair => $"{pair.Name}={pair.Value}"));

    private static SortedDictionary<string, string> CollectHeaders(HttpRequestMessage request)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in request.Headers.NonValidated)
        {
            var name = header.Key.ToLowerInvariant();
            if (name == "host" || name.StartsWith("x-amz-", StringComparison.Ordinal) || SignedHeaders.Contains(name))
            {
                var value = CollapseWhitespace(request.Headers.NonValidated[header.Key].ToString().Trim());
                Merge(headers, name, value);
            }
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers.NonValidated)
            {
                var name = header.Key.ToLowerInvariant();
                if (name.StartsWith("x-amz-", StringComparison.Ordinal) || SignedHeaders.Contains(name))
                {
                    var value = CollapseWhitespace(request.Content.Headers.NonValidated[header.Key].ToString().Trim());
                    Merge(headers, name, value);
                }
            }
        }

        return headers;
    }

    private static void Merge(SortedDictionary<string, string> headers, string name, string value) =>
        headers[name] = headers.TryGetValue(name, out var existing) ? $"{existing},{value}" : value;
}
