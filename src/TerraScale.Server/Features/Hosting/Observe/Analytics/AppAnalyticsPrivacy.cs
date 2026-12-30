using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal static class AppAnalyticsPrivacy
{
    public const string BotMethodDescription =
        "Empty User-Agent or ASCII case-insensitive substring match against a compiled fixed list of crawler, automation, headless browser, and HTTP client tokens (bot, crawler, spider, slurp, bingpreview, headlesschrome, puppeteer, playwright, selenium, webdriver, curl/, wget/, python-requests, go-http-client, etc.).";

    public const int MaxPathLength = 256;
    public const int MaxHostLength = 128;
    public const int MaxCampaignFieldLength = 64;
    public const int MaxEventNameLength = 64;
    public const int MaxPropKeyLength = 32;
    public const int MaxPropValueLength = 128;

    private static readonly string[] BotTokens =
    [
        "bot",
        "crawler",
        "spider",
        "slurp",
        "bingpreview",
        "mediapartners-google",
        "adsbot-google",
        "duckduckbot",
        "baiduspider",
        "yandex",
        "sogou",
        "exabot",
        "facebot",
        "ia_archiver",
        "applebot",
        "semrush",
        "ahrefs",
        "mj12bot",
        "dotbot",
        "petalbot",
        "bytespider",
        "gptbot",
        "claudebot",
        "anthropic-ai",
        "ccbot",
        "headlesschrome",
        "phantomjs",
        "puppeteer",
        "playwright",
        "selenium",
        "webdriver",
        "lighthouse",
        "pagespeed",
        "pingdom",
        "uptimerobot",
        "curl/",
        "wget/",
        "python-requests",
        "go-http-client",
        "java/",
        "apache-httpclient",
        "node-fetch",
        "axios/",
        "undici",
        "httpclient",
        "okhttp",
        "libwww-perl",
        "scrapy",
        "k6/",
    ];

    public static bool HasDoNotTrackOrGpc(HttpRequest request)
    {
        if (request.Headers.TryGetValue("DNT", out var dnt) && HasToken(dnt, "1"))
        {
            return true;
        }

        if (request.Headers.TryGetValue("Sec-GPC", out var gpc) && HasToken(gpc, "1"))
        {
            return true;
        }

        return false;
    }

    public static bool IsBotUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return true;
        }

        var span = userAgent.AsSpan();
        for (var i = 0; i < BotTokens.Length; i++)
        {
            if (span.Contains(BotTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static ulong ComputeVisitorHash(
        ReadOnlySpan<byte> dailyKey,
        string projectId,
        string app,
        string? tenantId,
        string? ip,
        string? userAgent)
    {
        if (dailyKey.IsEmpty)
        {
            return 0;
        }

        var input = string.Concat(
            projectId,
            "\0",
            app,
            "\0",
            tenantId ?? string.Empty,
            "\0",
            ip ?? string.Empty,
            "\0",
            userAgent ?? string.Empty);
        var maxBytes = Encoding.UTF8.GetByteCount(input);
        byte[]? rented = null;
        Span<byte> inputBytes = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var written = Encoding.UTF8.GetBytes(input, inputBytes);
            Span<byte> mac = stackalloc byte[32];
            HMACSHA256.HashData(dailyKey, inputBytes[..written], mac);
            var value = BinaryPrimitives.ReadUInt64LittleEndian(mac[..8]);
            CryptographicOperations.ZeroMemory(mac);
            return value == 0 ? 1UL : value;
        }
        finally
        {
            if (rented is not null)
            {
                Array.Clear(rented, 0, maxBytes);
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
            else
            {
                CryptographicOperations.ZeroMemory(inputBytes);
            }
        }
    }

    public static string NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "/";
        }

        var span = raw.AsSpan().Trim();
        var queryIdx = span.IndexOfAny('?', '#');
        if (queryIdx >= 0)
        {
            span = span[..queryIdx];
        }

        if (span.IsEmpty)
        {
            return "/";
        }

        if (span.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(span.ToString(), UriKind.Absolute, out var uri))
            {
                span = uri.AbsolutePath.AsSpan();
            }
            else
            {
                return "/";
            }
        }

        var sb = new StringBuilder(Math.Min(span.Length + 1, MaxPathLength));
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

            var end = pos;
            while (end < span.Length && span[end] != '/')
            {
                end++;
            }

            var segment = span[pos..end];
            if (segment is "." or "..")
            {
                pos = end;
                continue;
            }

            var normalized = IsIdLikeSegment(segment) ? ":id" : SanitizeSegment(segment);
            if (sb.Length + 1 + normalized.Length > MaxPathLength)
            {
                break;
            }

            sb.Append('/');
            sb.Append(normalized);
            pos = end;
        }

        return sb.Length == 0 ? "/" : sb.ToString();
    }

    public static string? ExtractReferrerHost(string? raw, string? ownHost)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host.Length is 0 or > MaxHostLength)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(ownHost))
        {
            var normalizedOwn = StripPort(ownHost).TrimEnd('.').ToLowerInvariant();
            if (string.Equals(host, normalizedOwn, StringComparison.Ordinal))
            {
                return null;
            }
        }

        for (var i = 0; i < host.Length; i++)
        {
            var c = host[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':' or '[' or ']'))
            {
                return null;
            }
        }

        return host;
    }

    public static string? ExtractCampaignKey(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return null;
        }

        var span = rawQuery.AsSpan();
        if (span.StartsWith('?'))
        {
            span = span[1..];
        }

        string source = string.Empty;
        string medium = string.Empty;
        string campaign = string.Empty;
        string term = string.Empty;
        string content = string.Empty;

        while (!span.IsEmpty)
        {
            var amp = span.IndexOf('&');
            var pair = amp >= 0 ? span[..amp] : span;
            span = amp >= 0 ? span[(amp + 1)..] : default;

            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = pair[..eq];
            var value = pair[(eq + 1)..];
            if (key.Equals("utm_source", StringComparison.OrdinalIgnoreCase))
            {
                source = SanitizeCampaignValue(value);
            }
            else if (key.Equals("utm_medium", StringComparison.OrdinalIgnoreCase))
            {
                medium = SanitizeCampaignValue(value);
            }
            else if (key.Equals("utm_campaign", StringComparison.OrdinalIgnoreCase))
            {
                campaign = SanitizeCampaignValue(value);
            }
            else if (key.Equals("utm_term", StringComparison.OrdinalIgnoreCase))
            {
                term = SanitizeCampaignValue(value);
            }
            else if (key.Equals("utm_content", StringComparison.OrdinalIgnoreCase))
            {
                content = SanitizeCampaignValue(value);
            }
        }

        if (source.Length == 0 && medium.Length == 0 && campaign.Length == 0 && term.Length == 0 && content.Length == 0)
        {
            return null;
        }

        return new AppAnalyticsCampaignParts(source, medium, campaign, term, content).Encode();
    }

    public static string? ReadCountry(HttpRequest request)
    {
        string[] headers = ["CF-IPCountry", "X-Country-Code", "X-TS-Country"];
        for (var i = 0; i < headers.Length; i++)
        {
            if (request.Headers.TryGetValue(headers[i], out var values) && values.Count > 0)
            {
                var normalized = NormalizeCountry(values[0]);
                if (normalized is not null)
                {
                    return normalized;
                }
            }
        }

        return null;
    }

    public static string? NormalizeCountry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 2)
        {
            return null;
        }

        var a = char.ToUpperInvariant(trimmed[0]);
        var b = char.ToUpperInvariant(trimmed[1]);
        if (!char.IsAsciiLetterUpper(a) || !char.IsAsciiLetterUpper(b))
        {
            return null;
        }

        if ((a == 'X' && b == 'X') || (a == 'T' && b == '1'))
        {
            return null;
        }

        return string.Create(2, (a, b), static (dest, state) =>
        {
            dest[0] = state.a;
            dest[1] = state.b;
        });
    }

    public static string ClassifyDevice(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return AppAnalyticsDevices.Unknown;
        }

        var span = userAgent.AsSpan();
        if (span.Contains("ipad", StringComparison.OrdinalIgnoreCase)
            || span.Contains("tablet", StringComparison.OrdinalIgnoreCase)
            || span.Contains("kindle", StringComparison.OrdinalIgnoreCase)
            || span.Contains("playbook", StringComparison.OrdinalIgnoreCase)
            || (span.Contains("android", StringComparison.OrdinalIgnoreCase) && !span.Contains("mobile", StringComparison.OrdinalIgnoreCase)))
        {
            return AppAnalyticsDevices.Tablet;
        }

        if (span.Contains("mobi", StringComparison.OrdinalIgnoreCase)
            || span.Contains("iphone", StringComparison.OrdinalIgnoreCase)
            || span.Contains("ipod", StringComparison.OrdinalIgnoreCase)
            || span.Contains("android", StringComparison.OrdinalIgnoreCase)
            || span.Contains("windows phone", StringComparison.OrdinalIgnoreCase))
        {
            return AppAnalyticsDevices.Mobile;
        }

        if (span.Contains("mozilla/", StringComparison.OrdinalIgnoreCase)
            || span.Contains("windows nt", StringComparison.OrdinalIgnoreCase)
            || span.Contains("macintosh", StringComparison.OrdinalIgnoreCase)
            || span.Contains("x11;", StringComparison.OrdinalIgnoreCase)
            || span.Contains("cros ", StringComparison.OrdinalIgnoreCase))
        {
            return AppAnalyticsDevices.Desktop;
        }

        return AppAnalyticsDevices.Unknown;
    }

    public static string NormalizeDevice(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            AppAnalyticsDevices.Desktop => AppAnalyticsDevices.Desktop,
            AppAnalyticsDevices.Mobile => AppAnalyticsDevices.Mobile,
            AppAnalyticsDevices.Tablet => AppAnalyticsDevices.Tablet,
            _ => AppAnalyticsDevices.Unknown,
        };

    public static bool IsValidEventName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxEventNameLength)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(name[0]))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or ':' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidPropKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxPropKeyLength)
        {
            return false;
        }

        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static KeyValuePair<string, string>[]? SanitizeProperties(IReadOnlyDictionary<string, string>? props)
    {
        if (props is null || props.Count == 0)
        {
            return null;
        }

        var list = new List<KeyValuePair<string, string>>(Math.Min(props.Count, AppAnalyticsConfig.MaxPropKeysPerEvent));
        foreach (var (key, value) in props)
        {
            if (list.Count >= AppAnalyticsConfig.MaxPropKeysPerEvent)
            {
                break;
            }

            if (!IsValidPropKey(key) || AppLogScrubber.IsSecretFieldName(key))
            {
                continue;
            }

            var cleanValue = AppLogScrubber.SanitizeMessage(value ?? string.Empty, MaxPropValueLength);
            list.Add(new KeyValuePair<string, string>(key, cleanValue));
        }

        return list.Count == 0 ? null : [.. list];
    }

    public static bool IsIdLikeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
        {
            return false;
        }

        var allDigits = true;
        var allHexOrDash = true;
        var hexDigits = 0;
        var dashes = 0;
        var digits = 0;
        var letters = 0;
        var allBase64Url = true;

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            var isDigit = char.IsAsciiDigit(c);
            var isLetter = char.IsAsciiLetter(c);
            var isHex = char.IsAsciiHexDigit(c);
            if (!isDigit)
            {
                allDigits = false;
            }
            else
            {
                digits++;
            }

            if (isLetter)
            {
                letters++;
            }

            if (isHex)
            {
                hexDigits++;
            }
            else if (c == '-')
            {
                dashes++;
            }
            else
            {
                allHexOrDash = false;
            }

            if (!isDigit && !isLetter && c is not ('-' or '_'))
            {
                allBase64Url = false;
            }
        }

        if (allDigits)
        {
            return true;
        }

        if (allHexOrDash && segment.Length == 36 && dashes == 4 && hexDigits == 32)
        {
            return true;
        }

        if (allHexOrDash && dashes == 0 && hexDigits >= 16)
        {
            return true;
        }

        if (segment.Length == 26 && digits >= 4 && letters >= 4 && IsUlidAlphabet(segment))
        {
            return true;
        }

        if (allBase64Url && segment.Length >= 16 && digits >= 2 && letters >= 2)
        {
            return true;
        }

        return false;
    }

    private static bool IsUlidAlphabet(ReadOnlySpan<char> segment)
    {
        for (var i = 0; i < segment.Length; i++)
        {
            var c = char.ToUpperInvariant(segment[i]);
            if (!char.IsAsciiDigit(c) && (c is < 'A' or > 'Z' or 'I' or 'L' or 'O' or 'U'))
            {
                return false;
            }
        }

        return true;
    }

    private static string SanitizeSegment(ReadOnlySpan<char> segment)
    {
        var sb = new StringBuilder(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.ToString();
    }

    private static string SanitizeCampaignValue(ReadOnlySpan<char> raw)
    {
        var unescaped = Uri.UnescapeDataString(raw.ToString().Replace('+', ' '));
        var scrubbed = AppLogScrubber.SanitizeMessage(unescaped.Trim(), MaxCampaignFieldLength);
        return scrubbed.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }

    private static string StripPort(string host)
    {
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            return close > 0 ? host[..(close + 1)] : host;
        }

        var colon = host.IndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }

    private static bool HasToken(Microsoft.Extensions.Primitives.StringValues values, string token)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i]?.Trim(), token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
