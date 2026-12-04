using System.Diagnostics.CodeAnalysis;
using Sentry;

namespace TerraScale.Server.Infrastructure;

public sealed class SentryEventScrubber(IHttpContextAccessor accessor)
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
    };

    private static readonly string[] SecretFragments =
    [
        "secret", "token", "password", "authorization", "cookie", "api_key", "apikey", "credential", "signature", "dsn",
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
        return transaction;
    }

    public Breadcrumb? BeforeBreadcrumb(Breadcrumb breadcrumb, SentryHint hint)
    {
        ArgumentNullException.ThrowIfNull(breadcrumb);
        if (breadcrumb.Data is not { Count: > 0 } data)
        {
            return breadcrumb;
        }

        var scrubbed = new Dictionary<string, string>(data.Count, StringComparer.Ordinal);
        var changed = false;
        foreach (var (key, value) in data)
        {
            var clean = IsSecretKey(key) ? Filtered : ScrubUrl(value);
            changed |= !string.Equals(clean, value, StringComparison.Ordinal);
            scrubbed[key] = clean;
        }

        return changed
            ? new Breadcrumb(breadcrumb.Message ?? string.Empty, breadcrumb.Type ?? "default", scrubbed, breadcrumb.Category, breadcrumb.Level)
            : breadcrumb;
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
            var name = Uri.UnescapeDataString(separator < 0 ? parts[i] : parts[i][..separator]);
            if (SecretQueryKeys.Contains(name) || IsSecretKey(name))
            {
                parts[i] = $"{(separator < 0 ? parts[i] : parts[i][..separator])}={Filtered}";
            }
        }

        var joined = string.Join('&', parts);
        return query.StartsWith('?') ? "?" + joined : joined;
    }

    public static bool IsSecretKey(string key) =>
        SecretHeaders.Contains(key) || SecretFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));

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

    [return: NotNullIfNotNull(nameof(url))]
    private static string? ScrubUrl(string? url)
    {
        if (url is null)
        {
            return null;
        }

        var mark = url.IndexOf('?', StringComparison.Ordinal);
        return mark < 0 ? url : url[..mark] + ScrubQuery(url[mark..]);
    }
}
