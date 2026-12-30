using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal static partial class ErrorScrubber
{
    public const int MaxTypeBytes = 128;
    public const int MaxMessageBytes = 4_096;
    public const int MaxTitleBytes = 256;
    public const int MaxCulpritBytes = 256;
    public const int MaxStackBytes = 16_384;
    public const int MaxNoteBytes = 2_000;
    public const int MaxFieldCount = 20;
    public const int MaxFieldNameBytes = 64;
    public const int MaxFieldValueBytes = 512;
    public const int MaxBreadcrumbLogs = 20;
    public const int MaxHostCalls = 20;
    public const int MaxPathBytes = 256;
    public const int MaxReleaseBytes = 128;

    private static readonly HashSet<string> ExtraForbiddenTokens = new(StringComparer.Ordinal)
    {
        "email", "mail", "ip", "ipv4", "ipv6", "body", "headers", "header",
        "query", "querystring", "phone", "mobile", "telephone", "address",
        "street", "dob", "birthdate", "ssn", "passport", "userid", "username",
        "fullname", "firstname", "lastname", "forwarded",
    };

    private static readonly HashSet<string> ExtraForbiddenCompounds = new(StringComparer.Ordinal)
    {
        "ipaddress", "remoteip", "clientip", "xforwardedfor", "xrealip",
        "useragent", "requestbody", "responsebody", "rawquery", "querystring",
        "emailaddress", "phonenumber", "streetaddress", "dateofbirth",
        "socialsecurity", "xapikey", "xauth",
    };

    private static readonly string[] KnownIdPrefixes =
    [
        "usr_", "ord_", "inv_", "doc_", "proj_", "ten_", "req_", "evt_",
        "job_", "msg_", "pay_", "sub_", "cus_", "txn_", "ses_", "key_", "app_", "rel_",
    ];

    private static readonly IReadOnlyDictionary<string, string> EmptyMap = new Dictionary<string, string>(0, StringComparer.Ordinal);

    public static bool IsForbiddenFieldName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            return false;
        }

        if (AppLogScrubber.IsSecretFieldName(name))
        {
            return true;
        }

        Span<char> tokenBuf = stackalloc char[64];
        Span<char> joinedBuf = stackalloc char[128];
        var tokenLen = 0;
        var joinedLen = 0;
        var overflow = false;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsAsciiLetterOrDigit(c))
            {
                if (tokenLen > 0 && !overflow && ExtraForbiddenTokens.Contains(new string(tokenBuf[..tokenLen])))
                {
                    return true;
                }

                tokenLen = 0;
                overflow = false;
                continue;
            }

            if (tokenLen > 0 && char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(name[i - 1]) || char.IsAsciiDigit(name[i - 1])))
            {
                if (!overflow && ExtraForbiddenTokens.Contains(new string(tokenBuf[..tokenLen])))
                {
                    return true;
                }

                tokenLen = 0;
                overflow = false;
            }

            var lower = char.ToLowerInvariant(c);
            if (tokenLen < tokenBuf.Length)
            {
                tokenBuf[tokenLen++] = lower;
            }
            else
            {
                overflow = true;
            }

            if (joinedLen < joinedBuf.Length)
            {
                joinedBuf[joinedLen++] = lower;
            }
        }

        if (tokenLen > 0 && !overflow && ExtraForbiddenTokens.Contains(new string(tokenBuf[..tokenLen])))
        {
            return true;
        }

        return joinedLen > 0 && ExtraForbiddenCompounds.Contains(new string(joinedBuf[..joinedLen]));
    }

    public static string ScrubText(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return ScrubExtended(AppLogScrubber.ScrubText(input));
    }

    public static string SanitizeLine(string? input, int maxBytes) =>
        AppLogScrubber.EscapeAndTruncateUtf8(ScrubText(input), maxBytes);

    public static string SanitizeMultiline(string? input, int maxBytes)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var scrubbed = ScrubText(input);
        var sb = new StringBuilder(Math.Min(scrubbed.Length, maxBytes));
        var bytes = 0;
        for (var i = 0; i < scrubbed.Length; i++)
        {
            var c = scrubbed[i];
            if (c == '\r')
            {
                continue;
            }

            if (c is '\n' or '\t')
            {
                if (bytes + 1 > maxBytes)
                {
                    break;
                }

                sb.Append(c);
                bytes++;
                continue;
            }

            if (c < 0x20 || c is >= '\x7F' and <= '\x9F')
            {
                continue;
            }

            var charBytes = c <= 0x7F ? 1 : c <= 0x7FF ? 2 : 3;
            if (bytes + charBytes > maxBytes)
            {
                break;
            }

            sb.Append(c);
            bytes += charBytes;
        }

        return sb.ToString();
    }

    public static string? HashUserId(byte[] hmacKey, AppKey appKey, string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var data = Encoding.UTF8.GetBytes($"{appKey.ProjectId}\0{appKey.Name}\0{userId.Trim()}");
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(hmacKey, data, mac);
        return Convert.ToHexStringLower(mac[..12]);
    }

    public static string SanitizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method) || method.Length > 16)
        {
            return string.Empty;
        }

        Span<char> upper = stackalloc char[method.Length];
        for (var i = 0; i < method.Length; i++)
        {
            var c = method[i];
            if (!char.IsAsciiLetter(c))
            {
                return string.Empty;
            }

            upper[i] = char.ToUpperInvariant(c);
        }

        return new string(upper);
    }

    public static string NormalizeRoutePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var span = rawPath.AsSpan().Trim();
        if (span.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var schemeEnd = span.IndexOf("://", StringComparison.Ordinal);
            var afterScheme = span[(schemeEnd + 3)..];
            var slash = afterScheme.IndexOf('/');
            span = slash >= 0 ? afterScheme[slash..] : "/".AsSpan();
        }

        var cut = span.Length;
        var q = span.IndexOf('?');
        if (q >= 0 && q < cut)
        {
            cut = q;
        }

        var hash = span.IndexOf('#');
        if (hash >= 0 && hash < cut)
        {
            cut = hash;
        }

        span = span[..cut];
        if (span.IsEmpty)
        {
            return "/";
        }

        var sb = new StringBuilder(Math.Min(span.Length + 8, MaxPathBytes));
        var pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && span[pos] == '/')
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            var segStart = pos;
            while (pos < span.Length && span[pos] != '/')
            {
                pos++;
            }

            var seg = span[segStart..pos];
            sb.Append('/');
            sb.Append(IsIdLikeSegment(seg) ? ":id" : seg);
        }

        return sb.Length == 0 ? "/" : SanitizeLine(sb.ToString(), MaxPathBytes);
    }

    public static bool IsIdLikeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
        {
            return false;
        }

        if (segment.IndexOf('@') >= 0)
        {
            return true;
        }

        var allDigits = true;
        var allHexOrDash = true;
        var hasDigit = false;
        var hasLetter = false;
        var hexCount = 0;
        var dashCount = 0;
        var dotCount = 0;

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
                hexCount++;
            }
            else
            {
                allDigits = false;
                if (IsHexDigit(c))
                {
                    hasLetter = true;
                    hexCount++;
                }
                else if (c == '-')
                {
                    dashCount++;
                }
                else
                {
                    allHexOrDash = false;
                    if (char.IsAsciiLetter(c))
                    {
                        hasLetter = true;
                    }
                    else if (c == '.')
                    {
                        dotCount++;
                    }
                }
            }
        }

        if (allDigits
            || (segment.Length == 36 && dashCount == 4 && allHexOrDash && segment[8] == '-' && segment[13] == '-' && segment[18] == '-' && segment[23] == '-')
            || (allHexOrDash && dashCount == 0 && hexCount >= 8)
            || (dotCount == 3 && TryMatchIpv4(segment, 0, out var ipEnd) && ipEnd == segment.Length)
            || (segment.Length == 10 && segment[4] == '-' && segment[7] == '-' && char.IsAsciiDigit(segment[0]) && char.IsAsciiDigit(segment[9])))
        {
            return true;
        }

        for (var i = 0; i < KnownIdPrefixes.Length; i++)
        {
            var prefix = KnownIdPrefixes[i];
            if (segment.Length > prefix.Length + 3 && segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return (segment.Length >= 16 && hasDigit && hasLetter && dotCount == 0)
            || (segment.Length >= 26 && dotCount == 0 && segment.IndexOf('_') < 0 && segment.IndexOf('-') < 0);
    }

    public static string NormalizeMessageTemplate(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var scrubbed = ScrubText(message);
        var span = scrubbed.AsSpan();
        var sb = new StringBuilder(Math.Min(span.Length, 256));
        var i = 0;
        while (i < span.Length && sb.Length < 256)
        {
            var c = span[i];
            if (c is '\r' or '\n')
            {
                break;
            }

            if (c == '0' && i + 2 < span.Length && span[i + 1] is 'x' or 'X' && IsHexDigit(span[i + 2]))
            {
                var j = i + 2;
                while (j < span.Length && IsHexDigit(span[j]))
                {
                    j++;
                }

                sb.Append("<hex>");
                i = j;
                continue;
            }

            if (TryMatchUuid(span, i, out var uuidEnd))
            {
                sb.Append("<id>");
                i = uuidEnd;
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                var j = i;
                while (j < span.Length && (char.IsAsciiDigit(span[j]) || span[j] == '.'))
                {
                    j++;
                }

                sb.Append("<n>");
                i = j;
                continue;
            }

            if (c is '\'' or '"')
            {
                var j = i + 1;
                while (j < span.Length && span[j] != c && j - i < 80)
                {
                    j++;
                }

                if (j < span.Length && span[j] == c)
                {
                    var inner = span[(i + 1)..j];
                    if (IsIdLikeSegment(inner) || inner.Length > 24)
                    {
                        sb.Append(c).Append("<str>").Append(c);
                        i = j + 1;
                        continue;
                    }
                }
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString().Trim();
    }

    public static IReadOnlyDictionary<string, string> ScrubMap(IReadOnlyDictionary<string, string>? input)
    {
        if (input is null || input.Count == 0)
        {
            return EmptyMap;
        }

        var result = new Dictionary<string, string>(Math.Min(input.Count, MaxFieldCount), StringComparer.Ordinal);
        var added = 0;
        foreach (var (rawKey, rawValue) in input)
        {
            if (added >= MaxFieldCount)
            {
                break;
            }

            var key = AppLogScrubber.EscapeAndTruncateUtf8(rawKey ?? string.Empty, MaxFieldNameBytes);
            if (key.Length == 0)
            {
                continue;
            }

            result[key] = IsForbiddenFieldName(rawKey ?? string.Empty)
                ? AppLogScrubber.Redacted
                : SanitizeLine(rawValue ?? string.Empty, MaxFieldValueBytes);
            added++;
        }

        return result;
    }

    public static IReadOnlyList<ErrorBreadcrumbLog> ScrubLogs(IReadOnlyList<ErrorBreadcrumbLog>? logs)
    {
        if (logs is null || logs.Count == 0)
        {
            return [];
        }

        var start = Math.Max(0, logs.Count - MaxBreadcrumbLogs);
        var count = logs.Count - start;
        var result = new ErrorBreadcrumbLog[count];
        for (var i = 0; i < count; i++)
        {
            var entry = logs[start + i];
            var level = entry.Level?.Trim().ToLowerInvariant() switch
            {
                "debug" => "debug",
                "warn" or "warning" => "warn",
                "error" => "error",
                _ => "info",
            };
            result[i] = new ErrorBreadcrumbLog(
                entry.Timestamp,
                level,
                SanitizeLine(entry.Message, 1024),
                entry.Fields is { Count: > 0 } ? ScrubMap(entry.Fields) : null);
        }

        return result;
    }

    public static IReadOnlyList<ErrorHostCall> ScrubHostCalls(IReadOnlyList<ErrorHostCall>? calls)
    {
        if (calls is null || calls.Count == 0)
        {
            return [];
        }

        var start = Math.Max(0, calls.Count - MaxHostCalls);
        var count = calls.Count - start;
        var result = new ErrorHostCall[count];
        for (var i = 0; i < count; i++)
        {
            var c = calls[start + i];
            result[i] = new ErrorHostCall(
                SanitizeToken(c.Service, "unknown"),
                SanitizeToken(c.Operation, "unknown"),
                Math.Max(0, c.StartMicroseconds),
                Math.Max(0, c.DurationMicroseconds),
                SanitizeToken(c.Outcome, "unknown"));
        }

        return result;
    }

    public static IReadOnlyList<ErrorHostCall> SnapshotTraceCalls(AppTrace? trace)
    {
        if (trace is null)
        {
            return [];
        }

        var (spans, _) = trace.Read();
        if (spans.Count == 0)
        {
            return [];
        }

        var start = Math.Max(0, spans.Count - MaxHostCalls);
        var count = spans.Count - start;
        var result = new ErrorHostCall[count];
        for (var i = 0; i < count; i++)
        {
            var s = spans[start + i];
            result[i] = new ErrorHostCall(
                SanitizeToken(s.Service, "unknown"),
                SanitizeToken(s.Operation, "unknown"),
                Math.Max(0, s.StartMicroseconds),
                Math.Max(0, s.DurationMicroseconds),
                SanitizeToken(s.Outcome, "unknown"));
        }

        return result;
    }

    public static string SanitizeToken(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64)
        {
            return fallback;
        }

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':'))
            {
                return fallback;
            }
        }

        return raw;
    }

    public static string SanitizeId(string? raw, int maxLen = 64)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return AppLogScrubber.EscapeAndTruncateUtf8(ScrubText(raw.Trim()), maxLen);
    }
}
