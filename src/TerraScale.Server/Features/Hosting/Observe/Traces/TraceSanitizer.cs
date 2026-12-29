using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal static class TraceSanitizer
{
    public const int MaxRouteBytes = 256;
    public const int MaxServiceLength = 64;
    public const int MaxOperationLength = 64;
    public const int MaxOutcomeLength = 48;
    public const int MaxMethodLength = 16;
    public const int MaxErrorCodeLength = 48;

    public static string NormalizeRoute(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "/";
        }

        var path = rawPath.AsSpan();
        var cut = path.Length;
        var queryIdx = path.IndexOf('?');
        if (queryIdx >= 0 && queryIdx < cut)
        {
            cut = queryIdx;
        }

        var fragIdx = path.IndexOf('#');
        if (fragIdx >= 0 && fragIdx < cut)
        {
            cut = fragIdx;
        }

        path = path[..cut];
        if (path.IsEmpty)
        {
            return "/";
        }

        var sb = new StringBuilder(Math.Min(path.Length + 1, MaxRouteBytes));
        var start = 0;
        while (start < path.Length)
        {
            while (start < path.Length && path[start] == '/')
            {
                start++;
            }

            if (start >= path.Length)
            {
                break;
            }

            var end = start;
            while (end < path.Length && path[end] != '/')
            {
                end++;
            }

            var segment = path[start..end];
            sb.Append('/');
            if (IsIdLikeSegment(segment))
            {
                sb.Append(":id");
            }
            else
            {
                sb.Append(segment);
            }

            start = end;
        }

        if (sb.Length == 0)
        {
            return "/";
        }

        return AppLogScrubber.EscapeAndTruncateUtf8(
            AppLogScrubber.ScrubText(sb.ToString()),
            MaxRouteBytes);
    }

    public static bool IsIdLikeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
        {
            return false;
        }

        if (segment.Contains('@'))
        {
            return true;
        }

        if (IsAllDigits(segment))
        {
            return true;
        }

        if (IsUuid(segment))
        {
            return true;
        }

        if (segment.Length >= 8 && IsAllHex(segment) && HasDigit(segment))
        {
            return true;
        }

        var underscore = segment.IndexOf('_');
        if (underscore is >= 1 and <= 12 && segment.Length - underscore - 1 >= 6)
        {
            var suffix = segment[(underscore + 1)..];
            if (IsAlphaNumDash(suffix) && (HasDigit(suffix) || HasMixedCase(suffix) || suffix.Length >= 16))
            {
                return true;
            }
        }

        if (segment.Length >= 16 && IsOpaqueToken(segment))
        {
            return true;
        }

        return false;
    }

    public static List<StoredTraceSpan> SanitizeSpans(IReadOnlyList<AppSpan> spans, int maxSpans)
    {
        var count = Math.Min(spans.Count, Math.Max(0, maxSpans));
        var list = new List<StoredTraceSpan>(count);
        for (var i = 0; i < count; i++)
        {
            var span = spans[i];
            list.Add(new StoredTraceSpan(
                SanitizeService(span.Service),
                SanitizeOperation(span.Operation),
                Math.Max(0L, span.StartMicroseconds),
                Math.Max(0L, span.DurationMicroseconds),
                SanitizeOutcome(span.Outcome)));
        }

        return list;
    }

    public static string SanitizeService(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxServiceLength)
        {
            return "unknown";
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('_' or '-' or '.'))
            {
                return "unknown";
            }
        }

        return value;
    }

    public static string SanitizeOperation(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxOperationLength)
        {
            return "invalid";
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':'))
            {
                return "invalid";
            }
        }

        return value;
    }

    public static string SanitizeOutcome(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxOutcomeLength)
        {
            return "error";
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('_' or '-'))
            {
                return "error";
            }
        }

        return value;
    }

    public static string SanitizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method) || method.Length > MaxMethodLength)
        {
            return "OTHER";
        }

        Span<char> upper = stackalloc char[method.Length];
        for (var i = 0; i < method.Length; i++)
        {
            var c = method[i];
            if (!char.IsAsciiLetter(c))
            {
                return "OTHER";
            }

            upper[i] = char.ToUpperInvariant(c);
        }

        return new string(upper);
    }

    public static string? SanitizeErrorCode(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        if (code.Length > MaxErrorCodeLength)
        {
            return "app_failed";
        }

        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('_' or '-'))
            {
                return "app_failed";
            }
        }

        return code;
    }

    public static string SanitizeTrigger(AppTrigger trigger) => trigger switch
    {
        AppTrigger.Http => "http",
        AppTrigger.Upload => "upload",
        AppTrigger.Live => "live",
        AppTrigger.Proxy => "proxy",
        AppTrigger.Socket => "socket",
        AppTrigger.Cron => "cron",
        AppTrigger.Queue => "queue",
        AppTrigger.Job => "job",
        AppTrigger.Payment => "payment",
        AppTrigger.Preflight => "preflight",
        AppTrigger.AppCall => "app_call",
        AppTrigger.Describe => "describe",
        _ => "other",
    };

    private static bool IsAllDigits(ReadOnlySpan<char> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllHex(ReadOnlySpan<char> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiHexDigit(s[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasDigit(ReadOnlySpan<char> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsAsciiDigit(s[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMixedCase(ReadOnlySpan<char> s)
    {
        var lower = false;
        var upper = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsAsciiLetterLower(c))
            {
                lower = true;
            }
            else if (char.IsAsciiLetterUpper(c))
            {
                upper = true;
            }

            if (lower && upper)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAlphaNumDash(ReadOnlySpan<char> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUuid(ReadOnlySpan<char> s)
    {
        if (s.Length != 36)
        {
            return false;
        }

        for (var i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
            {
                if (s[i] != '-')
                {
                    return false;
                }
            }
            else if (!char.IsAsciiHexDigit(s[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOpaqueToken(ReadOnlySpan<char> s)
    {
        var digits = 0;
        var letters = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (char.IsAsciiLetter(c))
            {
                letters++;
            }
            else if (c is not ('-' or '_'))
            {
                return false;
            }
        }

        return digits >= 2 && letters >= 2;
    }
}
