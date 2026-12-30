using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using Sentry;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SentryEventScrubber(IHttpContextAccessor? accessor = null, ServerConfig? config = null)
{
    public const string Filtered = "[Filtered]";

    private static readonly SearchValues<char> ScrubTriggerChars = SearchValues.Create(":=_\"bB@.");
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    private static readonly PropertyInfo? LogMessageProperty = typeof(SentryLog).GetProperty(nameof(SentryLog.Message));
    private static readonly PropertyInfo? LogTemplateProperty = typeof(SentryLog).GetProperty(nameof(SentryLog.Template));
    private static readonly PropertyInfo? LogParametersProperty = typeof(SentryLog).GetProperty(nameof(SentryLog.Parameters));

    private static readonly HashSet<string> SecretHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Referer",
        ReadCacheHeaders.EdgeAuthHeader,
        "Cookie",
        "Set-Cookie",
        "X-TerraScale-Peer-Secret",
        "X-TerraScale-Request-Proof",
        "X-Api-Key",
        "Stripe-Signature",
        "X-TerraScale-Console-Internal",
        "X-TerraScale-Bookmark",
    };

    private static readonly HashSet<string> SecretQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "code",
        "email",
        "next",
        "returnUrl",
        "return_url",
        "redirectUri",
        "redirect_uri",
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
        "request",
        "nonce",
        "code_challenge",
        "X-Amz-Signature",
        "X-Amz-Credential",
        "X-Amz-Security-Token",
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

        if (config is not null)
        {
            sentryEvent.SetTag("region", config.Region);
            sentryEvent.SetTag("node", config.Node);
        }

        StabilizeReport(sentryEvent);
        ScrubRequest(sentryEvent.Request);
        ScrubMessage(sentryEvent.Message);
        if (sentryEvent.SentryExceptions is { } exceptions)
        {
            foreach (var exception in exceptions)
            {
                exception.Value = ScrubText(exception.Value);
            }
        }

        foreach (var (key, value) in sentryEvent.Extra.ToList())
        {
            if (ScrubObject(key, value) is { } clean)
            {
                sentryEvent.SetExtra(key, clean);
            }
        }

        foreach (var (key, value) in sentryEvent.Tags.ToList())
        {
            if (ScrubValue(key, value) is { } clean)
            {
                sentryEvent.SetTag(key, clean);
            }
        }

        foreach (var (key, value) in sentryEvent.Contexts.ToList())
        {
            if (ScrubObject(key, value) is { } clean)
            {
                sentryEvent.Contexts[key] = clean;
            }
        }

        return sentryEvent;
    }

    private static void StabilizeReport(SentryEvent sentryEvent)
    {
        if (sentryEvent.Message is not { } message || !sentryEvent.Tags.TryGetValue("eventId", out var eventId))
        {
            return;
        }

        var formatted = message.Formatted ?? message.Message ?? string.Empty;
        switch (eventId)
        {
            case "LogInternalError":
                var code = sentryEvent.Tags.TryGetValue("ErrorCode", out var tagged) && tagged.Length > 0 ? tagged : "internal_error";
                SetReport(sentryEvent, message, $"Request failed with {code}", ["terrascale", "log", "request_failed", code]);
                break;
            case "LogStalledRequest":
                SetReport(sentryEvent, message, "Request stalled without sending a response byte", ["terrascale", "log", "stalled_request"]);
                break;
            case "LogBusyThread":
                SetReport(sentryEvent, message, "Thread has been busy without pause", ["terrascale", "log", "stalled_thread"]);
                break;
            case "LogWindowIncomplete":
                SetReport(sentryEvent, message, "Scheduled backup window ended with incomplete backups", ["terrascale", "log", "backup_window_incomplete"]);
                break;
            case "LogDataMissing":
                SetReport(sentryEvent, message, "Data missing: a database has no copy on any server", ["terrascale", "log", "data_missing"]);
                break;
            case "LogStopped":
                if (!formatted.Contains("database latency guard", StringComparison.Ordinal))
                {
                    return;
                }

                SetReport(sentryEvent, message, "Functions stopped by the database latency guard", ["terrascale", "log", "latency_guard"]);
                break;
            default:
                return;
        }
    }

    private static void SetReport(SentryEvent sentryEvent, SentryMessage message, string text, string[] fingerprint)
    {
        message.Message = text;
        message.Formatted = text;
        message.Params = null;
        sentryEvent.SetFingerprint(fingerprint);
    }

    public SentryTransaction? BeforeSendTransaction(SentryTransaction transaction, SentryHint hint)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (config is not null)
        {
            transaction.SetTag("region", config.Region);
            transaction.SetTag("node", config.Node);
        }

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
                var clean = IsSecretParameter(key) ? Filtered : ScrubText(value);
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
        var message = ScrubText(log.Message);
        if (!string.Equals(message, log.Message, StringComparison.Ordinal) && !TrySetInitOnly(LogMessageProperty, log, message))
        {
            return null;
        }

        var template = ScrubText(log.Template);
        if (!string.Equals(template, log.Template, StringComparison.Ordinal) && !TrySetInitOnly(LogTemplateProperty, log, template))
        {
            return null;
        }

        if (!log.Parameters.IsDefaultOrEmpty && log.Parameters.Any(static parameter => ScrubValue(parameter.Key, parameter.Value) is not null))
        {
            ImmutableArray<KeyValuePair<string, object>> clean = [.. log.Parameters.Select(static parameter =>
                ScrubValue(parameter.Key, parameter.Value) is { } scrubbed
                    ? new KeyValuePair<string, object>(parameter.Key, scrubbed)
                    : parameter)];
            if (!TrySetInitOnly(LogParametersProperty, log, clean))
            {
                return null;
            }
        }

        return log;
    }

    private static bool TrySetInitOnly(PropertyInfo? property, SentryLog log, object? value)
    {
        if (property?.SetMethod is null)
        {
            return false;
        }

        try
        {
            property.SetValue(log, value);
            return true;
        }
        catch (TargetInvocationException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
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

        var span = text.AsSpan();
        if (!span.ContainsAny(ScrubTriggerChars))
        {
            return text;
        }

        var current = text;
        if (current.AsSpan().Contains("://", StringComparison.Ordinal))
        {
            current = UrlPattern().Replace(current, static match => ScrubUrl(match.Value));
        }

        if (current.AsSpan().Contains("bearer", StringComparison.OrdinalIgnoreCase)
            || current.AsSpan().Contains("basic", StringComparison.OrdinalIgnoreCase))
        {
            current = BearerPattern().Replace(current, static match => match.Groups["scheme"].Value + " " + Filtered);
        }

        if (current.AsSpan().Contains('_'))
        {
            current = PrefixedSecretPattern().Replace(current, static match => match.Groups["prefix"].Value + Filtered);
        }

        if (current.AsSpan().Contains('"') && current.AsSpan().Contains(':'))
        {
            current = JsonKeyValuePattern().Replace(current, static match =>
                IsSecretParameter(match.Groups["key"].Value) && !string.Equals(match.Groups["value"].Value, Filtered, StringComparison.Ordinal)
                    ? match.Groups["head"].Value + Filtered + "\""
                    : match.Value);
        }

        if (current.AsSpan().IndexOfAny('=', ':') >= 0)
        {
            current = KeyValuePattern().Replace(current, static match =>
                IsSecretParameter(match.Groups["key"].Value) && !string.Equals(match.Groups["value"].Value, Filtered, StringComparison.Ordinal)
                    ? match.Groups["key"].Value + match.Groups["sep"].Value + Filtered
                    : match.Value);
        }

        if (current.AsSpan().Contains('@'))
        {
            current = EmailPattern().Replace(current, Filtered);
        }

        if (current.AsSpan().Contains(':'))
        {
            current = Ipv6Pattern().Replace(current, static match =>
                IsIpv6Address(match.Value) ? Filtered : match.Value);
        }

        if (current.AsSpan().Contains('.'))
        {
            var snapshot = current;
            current = Ipv4Pattern().Replace(snapshot, match =>
                IsAssemblyVersion(snapshot, match.Index) ? match.Value : Filtered);
        }

        return current;
    }

    private static bool IsIpv6Address(ReadOnlySpan<char> candidate)
    {
        var zone = candidate.IndexOf('%');
        var address = zone < 0 ? candidate : candidate[..zone];
        var firstColon = address.IndexOf(':');
        if (firstColon < 0 || firstColon == address.LastIndexOf(':') || !address.ContainsAny(HexDigits))
        {
            return false;
        }

        return IPAddress.TryParse(address, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6;
    }

    private static bool IsAssemblyVersion(string text, int matchIndex) =>
        matchIndex >= 8 && text.AsSpan(matchIndex - 8, 8).Equals("version=", StringComparison.OrdinalIgnoreCase);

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

    private static string? ScrubValue(string key, object? value) => IsSecretParameter(key)
        ? Filtered
        : (value is string text ? text : value is Uri uri ? uri.OriginalString : null) is { } raw
            && ScrubText(raw) is var clean
            && !string.Equals(clean, raw, StringComparison.Ordinal)
                ? clean
                : null;

    private static object? ScrubObject(string key, object? value)
    {
        if (IsSecretParameter(key))
        {
            return Filtered;
        }

        return value switch
        {
            string text when ScrubText(text) is var clean && !string.Equals(clean, text, StringComparison.Ordinal) => clean,
            IDictionary<string, object?> nested => ScrubDictionary(nested),
            IDictionary<string, string> flat => ScrubFlatDictionary(flat),
            object => null,
            null => null,
        };
    }

    private static object? ScrubDictionary(IDictionary<string, object?> nested)
    {
        var changed = false;
        foreach (var (innerKey, innerValue) in nested.ToList())
        {
            if (ScrubObject(innerKey, innerValue) is { } clean)
            {
                nested[innerKey] = clean;
                changed = true;
            }
        }

        return changed ? nested : null;
    }

    private static object? ScrubFlatDictionary(IDictionary<string, string> flat)
    {
        var changed = false;
        foreach (var (innerKey, innerValue) in flat.ToList())
        {
            if (ScrubValue(innerKey, innerValue) is { } clean)
            {
                flat[innerKey] = clean;
                changed = true;
            }
        }

        return changed ? flat : null;
    }

    private static void ScrubMessage(SentryMessage? message)
    {
        if (message is null)
        {
            return;
        }

        message.Message = ScrubText(message.Message);
        message.Formatted = ScrubText(message.Formatted);
        if (message.Params is { } parameters)
        {
            message.Params = [.. parameters.Select(static parameter => parameter is string text ? ScrubText(text) : parameter)];
        }
    }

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
        exception is OperationCanceledException oce
        && (accessor is not null
            ? accessor.HttpContext is { RequestAborted.IsCancellationRequested: true }
            : oce.CancellationToken.IsCancellationRequested);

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

    [GeneratedRegex(@"(?<head>""(?<key>[A-Za-z0-9_.\-]{1,64})""\s*:\s*"")(?<value>(?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonKeyValuePattern();

    [GeneratedRegex(@"\b(?<prefix>ts_sess_|ts_key_|ts_rt_|ts_cs_|ts_at_|sk_live_|sk_test_|rk_live_|rk_test_|whsec_)[A-Za-z0-9_\-]+", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedSecretPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9._%+\-])[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9:._\-])[0-9A-Fa-f:]{2,39}(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){0,3}(?:%[A-Za-z0-9._\-]+)?(?![A-Za-z0-9:_\-])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Pattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9._\-])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![A-Za-z0-9_\-]|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Pattern();
}
