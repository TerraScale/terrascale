using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    private const int MaxQueueNameLength = 128;
    private const int MaxExportNameLength = 64;

    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly SearchValues<char> QueueNameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.:");

    private static readonly SearchValues<char> ReservedLabelChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> FeatureKeyChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    private static readonly SearchValues<char> BundleNameChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");

    private static readonly FrozenSet<string> ReservedTenantFields = FrozenSet.Create(
        StringComparer.Ordinal, "id", "created_at", "updated_at");

    private static readonly FrozenSet<string> BlockedHostSuffixes = FrozenSet.Create(
        StringComparer.Ordinal,
        "localhost", "local", "internal", "localdomain", "arpa", "home.arpa");

    private static readonly SearchValues<char> DisallowedHostChars =
        SearchValues.Create(" \t\r\n/:?#@");

    private static string? NormalizeHostPattern(string? raw, out bool wildcard, out string error)
    {
        wildcard = false;
        error = "must be an exact hostname or one-level wildcard such as \"api.example.com\" or \"*.example.com\".";
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxHostLength)
        {
            return null;
        }

        if (raw.AsSpan().ContainsAny(DisallowedHostChars))
        {
            error = "must be a hostname without scheme, port, path, userinfo or whitespace.";
            return null;
        }

        var host = raw.ToLowerInvariant();
        if (host[^1] == '.')
        {
            host = host[..^1];
        }

        if (host.Length == 0)
        {
            return null;
        }

        if (host == "*")
        {
            error = "cannot be a bare \"*\". Use an exact hostname or \"*.domain\".";
            return null;
        }

        wildcard = host.StartsWith("*.", StringComparison.Ordinal);
        var zone = wildcard ? host[2..] : host;
        if (zone.Contains('*'))
        {
            error = "only supports a single leading wildcard \"*.domain\".";
            return null;
        }

        var ipCandidate = zone.Length >= 2 && zone[0] == '[' && zone[^1] == ']' ? zone[1..^1] : zone;
        if (IPAddress.TryParse(ipCandidate, out _))
        {
            error = "cannot be an IP address. Use a DNS domain name.";
            return null;
        }

        if (zone == "localhost")
        {
            error = "cannot use localhost. Use a public DNS domain name.";
            return null;
        }

        if (!AppOrigins.IsValidDomain(zone))
        {
            return null;
        }

        var labels = zone.Split('.');
        if (labels.Length < 2)
        {
            return null;
        }

        if (BlockedHostSuffixes.Contains(labels[^1])
            || BlockedHostSuffixes.Contains($"{labels[^2]}.{labels[^1]}"))
        {
            error = "cannot use localhost, .local, .internal or special-use suffixes. Use a public DNS domain name.";
            return null;
        }

        return wildcard ? "*." + zone : zone;
    }

    private static string? NormalizeFetchAllowEntry(string? raw, out string normalizedHost, out int port, out string error)
    {
        normalizedHost = string.Empty;
        port = 443;
        error = "must be an exact hostname, host:port, or *.domain pattern such as \"api.example.com\", \"api.example.com:8443\" or \"*.example.com\".";
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var colon = raw.IndexOf(':');
        if (colon < 0)
        {
            var host = NormalizeHostPattern(raw, out _, out error);
            if (host is null)
            {
                return null;
            }

            normalizedHost = host;
            return host;
        }

        if (raw.IndexOf(':', colon + 1) >= 0)
        {
            error = "must be a hostname with at most one :port suffix (1 to 65535).";
            return null;
        }

        var hostPart = raw[..colon];
        var portPart = raw[(colon + 1)..];
        if (hostPart.Length == 0 || !TryParsePort(portPart, out port))
        {
            error = "must specify a valid port between 1 and 65535 after ':'.";
            return null;
        }

        var normalized = NormalizeHostPattern(hostPart, out _, out error);
        if (normalized is null)
        {
            return null;
        }

        normalizedHost = normalized;
        return $"{normalized}:{port}";
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (text.Length is < 1 or > 5 || text[0] == '0')
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    private static string? NormalizeOrigin(string? raw, out string error)
    {
        error = "must be an origin such as \"https://example.com\" without a path, query or fragment.";
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        if (raw == "*")
        {
            error = "cannot be \"*\". List explicit origins such as \"https://example.com\".";
            return null;
        }

        if (raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            error = "cannot contain whitespace or control characters.";
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme is not ("https" or "http"))
        {
            error = "must use the https scheme (or http for localhost).";
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "cannot include userinfo.";
            return null;
        }

        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return null;
        }

        var authority = raw[(schemeEnd + 3)..];
        if (authority.AsSpan().IndexOfAny('/', '?', '#') >= 0)
        {
            error = "must not include a path, trailing slash, query or fragment.";
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.Scheme == "http" && host != "localhost")
        {
            error = "must use https unless the origin host is localhost.";
            return null;
        }

        if (host != "localhost" && (IPAddress.TryParse(host, out _) || !AppOrigins.IsValidDomain(host)))
        {
            error = "must use a valid DNS hostname.";
            return null;
        }

        var isDefaultPort = uri.IsDefaultPort;
        return isDefaultPort
            ? $"{uri.Scheme}://{host}"
            : $"{uri.Scheme}://{host}:{uri.Port}";
    }

    private static bool IsValidMountPath(string? path)
    {
        if (path == "/")
        {
            return true;
        }

        return path is { Length: >= 2 and <= MaxPathLength }
            && path[0] == '/'
            && path[1..].Split('/').All(static part =>
                part.Length > 0
                && part[0] != '_'
                && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    private static bool IsValidDnsLabel(string label) =>
        label.Length is >= 1 and <= 63
        && label[0] != '-'
        && label[^1] != '-'
        && !label.AsSpan().ContainsAnyExcept(ReservedLabelChars);

    private static bool IsExportName(string? value) =>
        value is { Length: >= 1 and <= MaxExportNameLength }
        && char.IsAsciiLetterLower(value[0])
        && (value.Length == 1 || value.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0);

    private static bool IsReservedExposeExport(string name) =>
        name is "handle" or "render" or "before_upload" or "describe_manifest"
        || name.StartsWith("on_", StringComparison.Ordinal)
        || name.StartsWith("payment_", StringComparison.Ordinal);

    private static bool IsValidFeatureKey(string? value) =>
        value is { Length: >= 1 and <= MaxFeatureKeyLength }
        && char.IsAsciiLetterOrDigit(value[0])
        && value.AsSpan().IndexOfAnyExcept(FeatureKeyChars) < 0;

    private static bool IsValidBundleName(string? value) =>
        value is { Length: >= 1 and <= MaxBundleNameLength }
        && char.IsAsciiLetterLower(value[0])
        && value[^1] != '-'
        && value.AsSpan().IndexOfAnyExcept(BundleNameChars) < 0;

    private static bool IsReservedTenantField(string name) =>
        ReservedTenantFields.Contains(name);

    private static bool PathsOverlap(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || (left != "/" && right.StartsWith(left + "/", StringComparison.Ordinal))
        || (right != "/" && left.StartsWith(right + "/", StringComparison.Ordinal));

    private static bool IsQueueName(string? value) =>
        value is { Length: >= 1 and <= MaxQueueNameLength }
        && value.AsSpan().IndexOfAnyExcept(QueueNameChars) < 0;

    private static bool IsSafeRelativePath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxRelativePathLength)
        {
            return false;
        }

        if (value[0] == '/' || value.AsSpan().IndexOfAny('\\', ':') >= 0 || value.Any(char.IsControl))
        {
            return false;
        }

        return value.Split('/').All(static part => part.Length > 0 && part != "..");
    }

    private static bool IsSafeUploadPrefix(string? value)
    {
        if (value is null || value.Length > MaxUploadPrefixLength)
        {
            return false;
        }

        if (value.Length == 0)
        {
            return true;
        }

        if (value[0] == '/' || value.AsSpan().IndexOfAny('\\', ':') >= 0 || value.Any(char.IsControl))
        {
            return false;
        }

        var parts = value.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part == ".." || (part.Length == 0 && i < parts.Length - 1))
            {
                return false;
            }
        }

        return true;
    }

}
