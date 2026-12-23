using System.Text;
using System.Text.RegularExpressions;

namespace TerraScale.Functions.JavaScript;

internal static partial class UrlParser
{
    private const int MaxLength = 16 * 1024;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*:")]
    private static partial Regex SchemePattern();

    public static string[]? Parse(string input, string? baseUrl)
    {
        input = input.Trim('\u0000', '\t', '\n', '\r', ' ', '\f').Replace("\t", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
        if (input.Length > MaxLength || baseUrl is { Length: > MaxLength })
        {
            return null;
        }

        Uri? uri;
        if (SchemePattern().IsMatch(input))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out uri))
            {
                return null;
            }
        }
        else
        {
            if (baseUrl is null || Parse(baseUrl, null) is not { } parsedBase
                || !Uri.TryCreate(parsedBase[0], UriKind.Absolute, out var root)
                || !Uri.TryCreate(root, input.Replace('\\', '/'), out uri))
            {
                return null;
            }
        }

        return Parts(uri);
    }

    public static string? Build(IReadOnlyList<string> parts)
    {
        if (parts.Count != 9)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(parts[1]);
        var protocol = parts[1].TrimEnd(':');
        var opaque = protocol is "mailto" or "data" or "javascript" or "urn" or "tel" or "blob";
        if (!opaque)
        {
            builder.Append("//");
            if (parts[2].Length > 0 || parts[3].Length > 0)
            {
                builder.Append(parts[2]);
                if (parts[3].Length > 0)
                {
                    builder.Append(':').Append(parts[3]);
                }

                builder.Append('@');
            }

            builder.Append(parts[4]);
            if (parts[5].Length > 0)
            {
                builder.Append(':').Append(parts[5]);
            }
        }

        builder.Append(parts[6]).Append(parts[7]).Append(parts[8]);
        return builder.ToString();
    }

    private static string[]? Parts(Uri uri)
    {
        if (uri.IsFile && !uri.OriginalString.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var protocol = scheme + ":";
        var userInfo = uri.UserInfo;
        var colon = userInfo.IndexOf(':', StringComparison.Ordinal);
        var username = colon < 0 ? userInfo : userInfo[..colon];
        var password = colon < 0 ? "" : userInfo[(colon + 1)..];
        var hostname = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost.ToLowerInvariant() : uri.Host.ToLowerInvariant();
        var port = uri.IsDefaultPort || uri.Port < 0 ? "" : uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var opaque = !uri.OriginalString.Contains("//", StringComparison.Ordinal) && uri.Host.Length == 0;
        var path = opaque ? uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped) : uri.AbsolutePath;
        if (!opaque && path.Length == 0)
        {
            path = "/";
        }

        var search = uri.Query;
        var hash = uri.Fragment;
        var parts = new[] { "", protocol, username, password, hostname, port, path, search, hash };
        var href = opaque ? protocol + path + search + hash : Build(parts);
        if (href is null)
        {
            return null;
        }

        parts[0] = href;
        return parts;
    }
}
