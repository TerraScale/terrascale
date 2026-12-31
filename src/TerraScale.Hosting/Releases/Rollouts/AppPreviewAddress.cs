using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Hosting;

public sealed record AppPreviewHost(
    string ProjectId,
    string? AppName,
    string? NamePrefix,
    string? NameHash,
    string ShortVersion);

public static class AppPreviewAddress
{
    public const int ShortVersionLength = 8;
    public const int MaxLabelLength = 63;

    private const int ProjectIdLength = 26;
    private const int DirectMaxNameLength = 26;
    private const int HashedMaxPrefixLength = 18;
    private const int NameHashLength = 7;

    private static readonly AppKey ProbeKey = new("00000000000000000000000000", "a");
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdef");
    private static readonly SearchValues<char> ProjectIdChars = SearchValues.Create("0123456789abcdefghjkmnpqrstvwxyz");
    private static readonly SearchValues<char> LabelChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");
    private static readonly ConditionalWeakTable<AppOrigins, OriginParts> PartsCache = [];

    public static bool ValidKey(string? key) =>
        key is { Length: >= 1 and <= 40 } && !key.AsSpan().ContainsAnyExcept(LabelChars);

    public static string Selector(string key) =>
        "k" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..ShortVersionLength];

    public static bool IsSelector(string value) =>
        value.Length == ShortVersionLength + 1 && value[0] == 'k' && !value.AsSpan(1).ContainsAnyExcept(HexChars);

    public static string ShortVersion(string fullVersion)
    {
        ArgumentNullException.ThrowIfNull(fullVersion);
        if (!AppOrigins.IsValidVersion(fullVersion))
        {
            throw new ArgumentException("Version must be a 64-character lowercase SHA-256 digest.", nameof(fullVersion));
        }

        return fullVersion[..ShortVersionLength];
    }

    public static bool IsValidShortOrFullVersion(string? value) =>
        value is { Length: >= ShortVersionLength and <= 64 }
        && !value.AsSpan().ContainsAnyExcept(HexChars);

    public static bool MatchesVersion(string fullVersion, string shortOrFull)
    {
        if (!AppOrigins.IsValidVersion(fullVersion) || !IsValidShortOrFullVersion(shortOrFull))
        {
            return false;
        }

        return shortOrFull.Length == 64
            ? string.Equals(fullVersion, shortOrFull, StringComparison.Ordinal)
            : fullVersion.StartsWith(shortOrFull, StringComparison.Ordinal);
    }

    public static string FormatLabel(AppKey key, string version)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidProjectId(key.ProjectId))
        {
            throw new ArgumentException("Invalid project ID.", nameof(key));
        }

        if (!AppOrigins.IsValidName(key.Name))
        {
            throw new ArgumentException("Invalid app name.", nameof(key));
        }

        var keyed = IsSelector(version);
        if (keyed)
        {
            version = version[1..];
        }
        var shortVer = AppOrigins.IsValidVersion(version)
            ? version[..ShortVersionLength]
            : (version is { Length: ShortVersionLength } && !version.AsSpan().ContainsAnyExcept(HexChars)
                ? version
                : throw new ArgumentException("Invalid release version.", nameof(version)));

        var projectLower = key.ProjectId.ToLowerInvariant();
        if (key.Name.Length <= DirectMaxNameLength)
        {
            return $"{(keyed ? '2' : '0')}{shortVer}-{key.Name}-{projectLower}";
        }

        var prefix = key.Name[..HashedMaxPrefixLength].TrimEnd('-');
        if (prefix.Length == 0)
        {
            prefix = key.Name[..1];
        }

        var hash = ComputeNameHash(key.Name);
        return $"{(keyed ? '3' : '1')}{shortVer}-{prefix}-{hash}-{projectLower}";
    }

    public static string FormatHost(AppOrigins origins, AppKey key, string version)
    {
        ArgumentNullException.ThrowIfNull(origins);
        if (!origins.Enabled)
        {
            return string.Empty;
        }

        var parts = GetParts(origins);
        return parts.Domain.Length == 0 ? string.Empty : $"{FormatLabel(key, version)}.{parts.Domain}";
    }

    public static string Url(AppOrigins origins, AppKey key, string version)
    {
        ArgumentNullException.ThrowIfNull(origins);
        if (!origins.Enabled)
        {
            return string.Empty;
        }

        var parts = GetParts(origins);
        if (parts.Domain.Length == 0)
        {
            return string.Empty;
        }

        var host = $"{FormatLabel(key, version)}.{parts.Domain}";
        return parts.Port is { } port ? $"{parts.Scheme}://{host}:{port}" : $"{parts.Scheme}://{host}";
    }

    public static bool IsPreviewHost(AppOrigins origins, string? host) =>
        host is not null && TryParse(origins, host, out _);

    public static bool TryParse(AppOrigins origins, string host, out AppPreviewHost parsed)
    {
        ArgumentNullException.ThrowIfNull(origins);
        parsed = null!;
        if (!origins.Enabled || string.IsNullOrEmpty(host))
        {
            return false;
        }

        var parts = GetParts(origins);
        if (parts.Domain.Length == 0)
        {
            return false;
        }

        var normalized = NormalizeHost(host);
        if (normalized.Length <= parts.Domain.Length + 1
            || normalized[^(parts.Domain.Length + 1)] != '.'
            || !normalized.EndsWith(parts.Domain, StringComparison.Ordinal))
        {
            return false;
        }

        var label = normalized.AsSpan(0, normalized.Length - parts.Domain.Length - 1);
        if (label.Length is < 1 or > MaxLabelLength || label.Contains('.'))
        {
            return false;
        }

        var kind = label[0];
        if (kind is not ('0' or '1' or '2' or '3'))
        {
            return false;
        }

        if (label.Length < 1 + ShortVersionLength + 1 + 1 + 1 + ProjectIdLength)
        {
            return false;
        }

        var shortSpan = label.Slice(1, ShortVersionLength);
        if (shortSpan.ContainsAnyExcept(HexChars) || label[1 + ShortVersionLength] != '-')
        {
            return false;
        }

        var projectSep = label.Length - ProjectIdLength - 1;
        if (projectSep <= 1 + ShortVersionLength || label[projectSep] != '-')
        {
            return false;
        }

        var projectSpan = label[^ProjectIdLength..];
        if (projectSpan[0] is < '0' or > '7' || projectSpan.ContainsAnyExcept(ProjectIdChars))
        {
            return false;
        }

        var middle = label[(1 + ShortVersionLength + 1)..projectSep];
        var projectId = projectSpan.ToString().ToUpperInvariant();
        var shortVersion = kind is '2' or '3' ? "k" + shortSpan.ToString() : shortSpan.ToString();

        if (kind is '0' or '2')
        {
            var appName = middle.ToString();
            if (appName.Length > DirectMaxNameLength || !AppOrigins.IsValidName(appName))
            {
                return false;
            }

            parsed = new AppPreviewHost(projectId, appName, null, null, shortVersion);
            return true;
        }

        var hashSep = middle.Length - NameHashLength - 1;
        if (hashSep < 1 || middle[hashSep] != '-')
        {
            return false;
        }

        var prefixSpan = middle[..hashSep];
        var hashSpan = middle[(hashSep + 1)..];
        if (prefixSpan.Length is < 1 or > HashedMaxPrefixLength
            || !char.IsAsciiLetterLower(prefixSpan[0])
            || prefixSpan[^1] == '-'
            || prefixSpan.ContainsAnyExcept(LabelChars)
            || hashSpan.Length != NameHashLength
            || hashSpan.ContainsAnyExcept(HexChars))
        {
            return false;
        }

        parsed = new AppPreviewHost(projectId, null, prefixSpan.ToString(), hashSpan.ToString(), shortVersion);
        return true;
    }

    public static string ComputeNameHash(string appName)
    {
        Span<byte> utf8 = stackalloc byte[64];
        var written = Encoding.UTF8.GetBytes(appName.AsSpan(), utf8);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8[..written], hash);
        return Convert.ToHexStringLower(hash[..4])[..NameHashLength];
    }

    public static bool MatchesHashedName(string appName, string namePrefix, string nameHash)
    {
        if (appName.Length <= DirectMaxNameLength || !AppOrigins.IsValidName(appName))
        {
            return false;
        }

        var expectedPrefix = appName[..HashedMaxPrefixLength].TrimEnd('-');
        if (expectedPrefix.Length == 0)
        {
            expectedPrefix = appName[..1];
        }

        return string.Equals(expectedPrefix, namePrefix, StringComparison.Ordinal)
            && string.Equals(ComputeNameHash(appName), nameHash, StringComparison.Ordinal);
    }

    private static string NormalizeHost(string host)
    {
        var span = host.AsSpan().Trim();
        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            span = span[..colon];
        }

        if (span.Length > 0 && span[^1] == '.')
        {
            span = span[..^1];
        }

        return span.ToString().ToLowerInvariant();
    }

    private static OriginParts GetParts(AppOrigins origins) =>
        PartsCache.GetValue(origins, static o => ExtractParts(o));

    private static OriginParts ExtractParts(AppOrigins origins)
    {
        if (!origins.Enabled)
        {
            return new OriginParts("https", string.Empty, null);
        }

        var sampleUrl = origins.Url(ProbeKey);
        if (string.IsNullOrEmpty(sampleUrl) || !Uri.TryCreate(sampleUrl, UriKind.Absolute, out var uri))
        {
            return new OriginParts("https", string.Empty, null);
        }

        var dot = uri.Host.IndexOf('.');
        if (dot <= 0 || dot >= uri.Host.Length - 1)
        {
            return new OriginParts(uri.Scheme, string.Empty, null);
        }

        var domain = uri.Host[(dot + 1)..].ToLowerInvariant();
        int? port = uri.IsDefaultPort ? null : uri.Port;
        return new OriginParts(uri.Scheme, domain, port);
    }

    private sealed record OriginParts(string Scheme, string Domain, int? Port);
}
