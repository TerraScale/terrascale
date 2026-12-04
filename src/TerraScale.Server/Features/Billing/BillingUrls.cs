namespace TerraScale.Server.Features.Billing;

public static class BillingUrls
{
    public const string RedirectRule =
        "must be an absolute URL on this TerraScale origin (or its regional subdomain).";

    public static bool IsAllowedRedirect(string? value, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (value is not { Length: > 0 and <= 2048 }
            || !Uri.TryCreate(value, UriKind.Absolute, out var target)
            || !Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var origin))
        {
            return false;
        }

        if (target.UserInfo.Length != 0
            || target.Scheme is not ("https" or "http")
            || !string.Equals(target.Scheme, origin.Scheme, StringComparison.Ordinal)
            || target.Port != origin.Port)
        {
            return false;
        }

        return SameSite(target.Host, origin.Host, config.Region);
    }

    private static bool SameSite(string targetHost, string originHost, string region)
    {
        if (string.Equals(targetHost, originHost, StringComparison.OrdinalIgnoreCase)
            || (IsLoopback(targetHost) && IsLoopback(originHost)))
        {
            return true;
        }

        if (region.Length == 0)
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
