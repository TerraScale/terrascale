using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed class SigV4Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";
    public const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    public const string ContentSha256Header = "x-amz-content-sha256";
    public const string DateHeader = "x-amz-date";
    public const string SecurityTokenHeader = "x-amz-security-token";

    private const string Service = "s3";
    private const string Terminator = "aws4_request";

    private static readonly HashSet<string> SignedContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-type",
        "content-md5",
        "range",
    };

    private readonly string _accessKey;
    private readonly byte[] _secretKeyBytes;
    private readonly string _region;
    private readonly TimeProvider _timeProvider;
    private readonly string _sessionToken;

    public SigV4Signer(string accessKey, string secretKey, string region, TimeProvider timeProvider)
        : this(accessKey, secretKey, region, string.Empty, timeProvider)
    {
    }

    public SigV4Signer(string accessKey, string secretKey, string region, string sessionToken, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessKey);
        ArgumentException.ThrowIfNullOrEmpty(secretKey);
        ArgumentException.ThrowIfNullOrEmpty(region);
        _accessKey = accessKey;
        _secretKeyBytes = Encoding.UTF8.GetBytes($"AWS4{secretKey}");
        _region = region;
        _timeProvider = timeProvider;
        _sessionToken = sessionToken ?? string.Empty;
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
        var stringToSign = $"{Algorithm}\n{amzDate}\n{scope}\n{HexSha256(canonicalRequest)}";
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(DeriveSigningKey(dateStamp), Encoding.UTF8.GetBytes(stringToSign)));
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"{Algorithm} Credential={_accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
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
        var query = uri.Query;
        if (query.Length <= 1)
        {
            return string.Empty;
        }

        var pairs = new List<(string Name, string Value)>();
        foreach (var part in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            var name = separator < 0 ? part : part[..separator];
            var value = separator < 0 ? string.Empty : part[(separator + 1)..];
            pairs.Add((UriEncode(Uri.UnescapeDataString(name), false), UriEncode(Uri.UnescapeDataString(value), false)));
        }

        pairs.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Value, right.Value);
        });
        return string.Join('&', pairs.Select(static pair => $"{pair.Name}={pair.Value}"));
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

    private static SortedDictionary<string, string> CollectHeaders(HttpRequestMessage request)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in request.Headers)
        {
            var name = header.Key.ToLowerInvariant();
            if (name == "host" || name.StartsWith("x-amz-", StringComparison.Ordinal) || SignedContentHeaders.Contains(name))
            {
                Merge(headers, name, JoinValues(header.Value));
            }
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                var name = header.Key.ToLowerInvariant();
                if (name.StartsWith("x-amz-", StringComparison.Ordinal) || SignedContentHeaders.Contains(name))
                {
                    Merge(headers, name, JoinValues(header.Value));
                }
            }
        }

        return headers;
    }

    private static string JoinValues(IEnumerable<string> values) =>
        string.Join(',', values.Select(static value => CollapseWhitespace(value.Trim())));

    private static void Merge(SortedDictionary<string, string> headers, string name, string value) =>
        headers[name] = headers.TryGetValue(name, out var existing) ? $"{existing},{value}" : value;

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

    private static string HexSha256(string value) => HexSha256(Encoding.UTF8.GetBytes(value));

    private byte[] DeriveSigningKey(string dateStamp)
    {
        var dateKey = HMACSHA256.HashData(_secretKeyBytes, Encoding.UTF8.GetBytes(dateStamp));
        var regionKey = HMACSHA256.HashData(dateKey, Encoding.UTF8.GetBytes(_region));
        var serviceKey = HMACSHA256.HashData(regionKey, Encoding.UTF8.GetBytes(Service));
        return HMACSHA256.HashData(serviceKey, Encoding.UTF8.GetBytes(Terminator));
    }
}
