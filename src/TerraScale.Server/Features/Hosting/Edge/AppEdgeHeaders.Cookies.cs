using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge;

internal static partial class AppEdgeHeaders
{
    internal static string SessionCookieName(bool isHttps) =>
        AppWeb.SessionCookieName(isHttps);

    internal static bool IsReservedCookieName(string name) =>
        string.Equals(name, AppBookmarkCookie.SecureName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, AppBookmarkCookie.LocalName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, HttpsSessionCookie, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, LocalSessionCookie, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, SecureSessionCookie, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(HttpsSessionCookie + "-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(LocalSessionCookie + "-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(SecureSessionCookie + "-", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ts_session", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "__Host-ts-session", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, HttpsPreviewCookie, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, LocalPreviewCookie, StringComparison.OrdinalIgnoreCase);

    internal static string ReadSessionToken(HttpRequest request) =>
        request.Cookies[SessionCookieName(request.IsHttps)] ?? string.Empty;

    internal static bool TryApplyGuestCookies(AppEdgeRequest request, JsonElement cookiesElement, out bool anyApplied)
    {
        anyApplied = false;
        if (cookiesElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        if (cookiesElement.GetArrayLength() > MaxResponseCookies)
        {
            return false;
        }

        var responseCookies = request.Http.Response.Cookies;
        var defaultPath = request.Mount.Length > 0 ? request.Mount : "/";

        foreach (var item in cookiesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var name = nameEl.GetString()!;
            var value = valueEl.GetString()!;
            if (!IsValidCookieName(name) || !IsValidCookieValue(value) || IsReservedCookieName(name))
            {
                continue;
            }

            if (item.TryGetProperty("domain", out var domainEl) && domainEl.ValueKind != JsonValueKind.Null)
            {
                if (domainEl.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var domain = domainEl.GetString()!;
                if (domain.Length > 0 && !IsExactRequestHost(domain, request.Host))
                {
                    continue;
                }
            }

            var path = defaultPath;
            if (item.TryGetProperty("path", out var pathEl) && pathEl.ValueKind != JsonValueKind.Null)
            {
                if (pathEl.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var requestedPath = pathEl.GetString()!;
                if (requestedPath.Length > 0)
                {
                    if (!IsSafeCookiePath(requestedPath, request.Mount))
                    {
                        continue;
                    }

                    path = requestedPath;
                }
            }

            var httpOnly = true;
            if (item.TryGetProperty("httpOnly", out var httpOnlyEl) && httpOnlyEl.ValueKind != JsonValueKind.Null)
            {
                if (httpOnlyEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return false;
                }

                httpOnly = httpOnlyEl.GetBoolean();
            }

            var secure = true;
            if (item.TryGetProperty("secure", out var secureEl) && secureEl.ValueKind != JsonValueKind.Null)
            {
                if (secureEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return false;
                }

                secure = secureEl.GetBoolean();
            }

            var sameSite = SameSiteMode.Lax;
            if (item.TryGetProperty("sameSite", out var sameSiteEl) && sameSiteEl.ValueKind != JsonValueKind.Null)
            {
                if (sameSiteEl.ValueKind != JsonValueKind.String || !TryParseSameSite(sameSiteEl.GetString()!, out sameSite))
                {
                    continue;
                }
            }

            TimeSpan? maxAge = null;
            if (item.TryGetProperty("maxAge", out var maxAgeEl) && maxAgeEl.ValueKind != JsonValueKind.Null)
            {
                if (maxAgeEl.ValueKind != JsonValueKind.Number || !maxAgeEl.TryGetInt64(out var seconds))
                {
                    return false;
                }

                maxAge = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, MaxCookieMaxAgeSeconds));
            }

            if (sameSite == SameSiteMode.None && !secure)
            {
                continue;
            }

            if (name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase) && (!secure || path != "/"))
            {
                continue;
            }

            if (name.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) && !secure)
            {
                continue;
            }

            responseCookies.Append(name, value, new CookieOptions
            {
                HttpOnly = httpOnly,
                Secure = secure,
                SameSite = sameSite,
                Path = path,
                MaxAge = maxAge,
            });
            anyApplied = true;
        }

        return true;
    }

    private static bool IsValidCookieName(string name) =>
        name.Length is >= 1 and <= MaxCookieNameLength && !name.AsSpan().ContainsAnyExcept(TokenChars);

    private static bool IsValidCookieValue(string value)
    {
        if (value.Length > MaxCookieValueLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c <= 0x1f || c == 0x7f || c == ';')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsExactRequestHost(string domain, string requestHost)
    {
        var trimmed = domain.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '.')
        {
            return false;
        }

        return string.Equals(trimmed.TrimEnd('.').ToLowerInvariant(), requestHost, StringComparison.Ordinal);
    }

    private static bool IsSafeCookiePath(string path, string mount)
    {
        if (path.Length is 0 or > MaxCookiePathLength || path[0] != '/')
        {
            return false;
        }

        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c <= 0x1f || c == 0x7f || c is ';' or '\\' or '?' or '#')
            {
                return false;
            }
        }

        if (path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment is "." or "..")
            {
                return false;
            }
        }

        if (IsHostOwnedPath(path))
        {
            return false;
        }

        if (mount.Length == 0)
        {
            return true;
        }

        if (!string.Equals(path, mount, StringComparison.Ordinal)
            && !(path.Length > mount.Length && path.StartsWith(mount, StringComparison.Ordinal) && path[mount.Length] == '/'))
        {
            return false;
        }

        var suffix = path.Length == mount.Length ? "/" : path[mount.Length..];
        return !IsHostOwnedPath(suffix);
    }

    private static bool TryParseSameSite(string value, out SameSiteMode mode)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "lax":
                mode = SameSiteMode.Lax;
                return true;
            case "strict":
                mode = SameSiteMode.Strict;
                return true;
            case "none":
                mode = SameSiteMode.None;
                return true;
            default:
                mode = SameSiteMode.Lax;
                return false;
        }
    }

    private static IEnumerable<(string Name, string Value)> EnumerateCookieHeader(string header)
    {
        var index = 0;
        while (index < header.Length)
        {
            var semi = header.IndexOf(';', index);
            var end = semi < 0 ? header.Length : semi;
            var part = header.AsSpan(index, end - index).Trim();
            index = semi < 0 ? header.Length : semi + 1;
            if (part.IsEmpty)
            {
                continue;
            }

            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var name = part[..eq].Trim();
            if (name.IsEmpty)
            {
                continue;
            }

            yield return (name.ToString(), part[(eq + 1)..].Trim().ToString());
        }
    }
}
