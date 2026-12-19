using System.Globalization;
using System.Net;

namespace TerraScale.Server.Features.Billing;

public static class BillingUrls
{
    public const string RedirectRule =
        "must be an absolute URL on this TerraScale origin (or its regional subdomain).";

    public static bool IsAllowedRedirect(string? value, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (value is not { Length: > 0 and <= 2048 }
            || HasForbiddenCharacters(value)
            || !HasCleanAuthority(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var target)
            || !Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var origin))
        {
            return false;
        }

        if (target.UserInfo.Length != 0
            || target.Scheme is not ("https" or "http")
            || !string.Equals(target.Scheme, origin.Scheme, StringComparison.Ordinal)
            || target.Port != origin.Port
            || !HostMatchesRawAuthority(value, target.Host))
        {
            return false;
        }

        return SameSite(target.Host, origin.Host, config.Region);
    }

    private static bool HasForbiddenCharacters(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch)
                || char.IsWhiteSpace(ch)
                || ch == '\\'
                || char.GetUnicodeCategory(ch) == UnicodeCategory.Format)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasCleanAuthority(string value)
    {
        var schemeEnd = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
            : value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7
            : -1;
        if (schemeEnd < 0 || schemeEnd >= value.Length)
        {
            return false;
        }

        var authorityEnd = value.IndexOfAny(['/', '?', '#'], schemeEnd);
        var authority = authorityEnd < 0 ? value.AsSpan(schemeEnd) : value.AsSpan(schemeEnd, authorityEnd - schemeEnd);
        return authority.Length > 0 && !authority.Contains('@');
    }

    private static bool HostMatchesRawAuthority(string value, string parsedHost)
    {
        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var authorityEnd = value.IndexOfAny(['/', '?', '#'], schemeEnd);
        var authority = authorityEnd < 0 ? value.AsSpan(schemeEnd) : value.AsSpan(schemeEnd, authorityEnd - schemeEnd);
        ReadOnlySpan<char> rawHost;
        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            rawHost = authority[..(close + 1)];
        }
        else
        {
            var colon = authority.IndexOf(':');
            rawHost = colon < 0 ? authority : authority[..colon];
        }

        return rawHost.Equals(parsedHost.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameSite(string targetHost, string originHost, string region)
    {
        if (string.Equals(targetHost, originHost, StringComparison.OrdinalIgnoreCase)
            || (IsLoopback(targetHost) && IsLoopback(originHost)))
        {
            return true;
        }

        if (region.Length == 0 || IsLoopback(originHost) || IPAddress.TryParse(originHost.Trim('[', ']'), out _))
        {
            return false;
        }

        var regional = $"{region}.";
        return string.Equals(targetHost, regional + originHost, StringComparison.OrdinalIgnoreCase)
            || (originHost.StartsWith(regional, StringComparison.OrdinalIgnoreCase)
                && originHost.Length > regional.Length
                && string.Equals(targetHost, originHost[regional.Length..], StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "[::1]", StringComparison.Ordinal);
}
