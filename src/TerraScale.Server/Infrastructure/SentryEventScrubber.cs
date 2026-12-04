using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Sentry;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SentryEventScrubber(IHttpContextAccessor accessor)
{
    public const string Filtered = "[Filtered]";

    private static readonly HashSet<string> SecretHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        "X-TerraScale-Peer-Secret",
        "X-TerraScale-Request-Proof",
        "X-Api-Key",
        "Stripe-Signature",
    };

    private static readonly HashSet<string> SecretQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "code",
        "token",
        "state",
        "client_secret",
        "key",
        "access_token",
        "refresh_token",
        "id_token",
        "password",
        "verifier",
        "code_verifier",
    };

    private static readonly string[] SecretFragments =
    [
        "secret", "token", "password", "authorization", "cookie", "api_key", "apikey", "credential", "signature", "dsn", "verifier",
    ];

    public SentryEvent? BeforeSend(SentryEvent sentryEvent, SentryHint hint)
    {
        ArgumentNullException.ThrowIfNull(sentryEvent);
        if (IsClientDisconnect(sentryEvent.Exception))
        {
            return null;
        }

        ScrubRequest(sentryEvent.Request);
        foreach (var key in sentryEvent.Extra.Keys.Where(IsSecretKey).ToList())
        {
            sentryEvent.SetExtra(key, Filtered);
        }

        foreach (var key in sentryEvent.Tags.Keys.Where(IsSecretKey).ToList())
        {
            sentryEvent.SetTag(key, Filtered);
        }

        return sentryEvent;
    }

    public SentryTransaction? BeforeSendTransaction(SentryTransaction transaction, SentryHint hint)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ScrubRequest(transaction.Request);
        transaction.Description = ScrubText(transaction.Description);
        foreach (var (key, value) in transaction.Data.ToList())
        {
            if (ScrubValue(key, value) is { } clean)
            {
                transaction.SetData(key, clean);
            }
        }

        foreach (var (key, value) in transaction.Tags.ToList())
        {
            if (ScrubValue(key, value) is { } clean)
            {
                transaction.SetTag(key, clean);
            }
        }

        foreach (var span in transaction.Spans)
        {
            ScrubSpan(span);
        }

        return transaction;
    }

    public Breadcrumb? BeforeBreadcrumb(Breadcrumb breadcrumb, SentryHint hint)
    {
        ArgumentNullException.ThrowIfNull(breadcrumb);
        var message = ScrubText(breadcrumb.Message);
        var changed = !string.Equals(message, breadcrumb.Message, StringComparison.Ordinal);
        Dictionary<string, string>? scrubbed = null;
        if (breadcrumb.Data is { Count: > 0 } data)
        {
            scrubbed = new Dictionary<string, string>(data.Count, StringComparer.Ordinal);
            foreach (var (key, value) in data)
            {
                var clean = IsSecretKey(key) ? Filtered : ScrubText(value);
                changed |= !string.Equals(clean, value, StringComparison.Ordinal);
                scrubbed[key] = clean;
            }
        }

        return changed
            ? new Breadcrumb(message ?? string.Empty, breadcrumb.Type ?? "default", scrubbed, breadcrumb.Category, breadcrumb.Level)
            : breadcrumb;
    }

    public static SentryLog? BeforeSendLog(SentryLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!string.Equals(ScrubText(log.Message), log.Message, StringComparison.Ordinal))
        {
            return null;
        }

        if (!log.Parameters.IsDefaultOrEmpty && log.Parameters.Any(static parameter => ScrubValue(parameter.Key, parameter.Value) is not null))
        {
            return null;
        }

        return log;
    }

    public static string ScrubQuery(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        var trimmed = query.TrimStart('?');
        var parts = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var separator = parts[i].IndexOf('=', StringComparison.Ordinal);
            var rawName = separator < 0 ? parts[i] : parts[i][..separator];
            if (IsSecretParameter(Unescape(rawName)))
            {
                parts[i] = $"{rawName}={Filtered}";
            }
        }

        var joined = string.Join('&', parts);
        return query.StartsWith('?') ? "?" + joined : joined;
    }

    public static bool IsSecretKey(string key) =>
        SecretHeaders.Contains(key) || SecretFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    [return: NotNullIfNotNull(nameof(text))]
    public static string? ScrubText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var withoutUrls = UrlPattern().Replace(text, static match => ScrubUrl(match.Value));
        var withoutBearer = BearerPattern().Replace(withoutUrls, static match => match.Groups["scheme"].Value + " " + Filtered);
        return KeyValuePattern().Replace(withoutBearer, static match =>
            IsSecretKey(match.Groups["key"].Value) && !string.Equals(match.Groups["value"].Value, Filtered, StringComparison.Ordinal)
                ? match.Groups["key"].Value + match.Groups["sep"].Value + Filtered
                : match.Value);
    }

    [return: NotNullIfNotNull(nameof(url))]
    public static string? ScrubUrl(string? url)
    {
        if (url is null)
        {
            return null;
        }

        var hash = url.IndexOf('#', StringComparison.Ordinal);
        var withoutFragment = hash < 0 ? url : url[..hash];
        var withoutUserInfo = StripUserInfo(withoutFragment);
        var mark = withoutUserInfo.IndexOf('?', StringComparison.Ordinal);
        return mark < 0 ? withoutUserInfo : withoutUserInfo[..mark] + ScrubQuery(withoutUserInfo[mark..]);
    }

    private static string StripUserInfo(string url)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return url;
        }

        var authorityStart = scheme + 3;
        var authorityEnd = url.IndexOfAny(['/', '?', '#'], authorityStart);
        var authorityLength = (authorityEnd < 0 ? url.Length : authorityEnd) - authorityStart;
        var at = url.LastIndexOf('@', authorityStart + authorityLength - 1, authorityLength);
        return at < 0 ? url : url[..authorityStart] + url[(at + 1)..];
    }

    private static bool IsSecretParameter(string name) => SecretQueryKeys.Contains(name) || IsSecretKey(name);

    private static string Unescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static string? ScrubValue(string key, object? value) => IsSecretKey(key) || SecretQueryKeys.Contains(key)
        ? Filtered
        : (value is string text ? text : value is Uri uri ? uri.OriginalString : null) is { } raw
            && ScrubText(raw) is var clean
            && !string.Equals(clean, raw, StringComparison.Ordinal)
                ? clean
                : null;

    private static void ScrubSpan(SentrySpan span)
    {
        span.Description = ScrubText(span.Description);
        foreach (var (key, value) in span.Data.ToList())
        {
            if (ScrubValue(key, value) is { } clean)
            {
                span.SetData(key, clean);
            }
        }

        foreach (var (key, value) in span.Tags.ToList())
        {
            if (ScrubValue(key, value) is { } clean)
            {
                span.SetTag(key, clean);
            }
        }
    }

    private bool IsClientDisconnect(Exception? exception) =>
        exception is OperationCanceledException && accessor.HttpContext is { RequestAborted.IsCancellationRequested: true };

    private static void ScrubRequest(SentryRequest request)
    {
        foreach (var name in request.Headers.Keys.Where(IsSecretKey).ToList())
        {
            request.Headers[name] = Filtered;
        }

        if (request.Cookies is { Length: > 0 })
        {
            request.Cookies = Filtered;
        }

        request.QueryString = ScrubQuery(request.QueryString);
        request.Url = ScrubUrl(request.Url);
        if (request.Data is not null)
        {
            request.Data = Filtered;
        }

        foreach (var key in request.Env.Keys.Where(IsSecretKey).ToList())
        {
            request.Env[key] = Filtered;
        }
    }

    [GeneratedRegex(@"\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]{8,}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?<key>[A-Za-z0-9_.\-]+)(?<sep>\s*[=:]\s*)(?<value>[^\s&;,""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValuePattern();
}
