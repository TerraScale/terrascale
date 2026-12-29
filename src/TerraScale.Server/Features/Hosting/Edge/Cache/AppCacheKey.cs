using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

[Flags]
internal enum AppCacheVaryFlags : byte
{
    None = 0,
    AcceptEncoding = 1,
    AcceptLanguage = 2,
}

internal readonly record struct AppCacheKey(
    AppKey App,
    string Version,
    string Host,
    string Mount,
    string Tenant,
    string Path,
    string SortedQuery)
{
    public int EstimateBytes() =>
        128
        + (App.ProjectId.Length + App.Name.Length + Version.Length + Host.Length + Mount.Length + Tenant.Length + Path.Length + SortedQuery.Length) * 2;
}

internal readonly record struct AppCacheVariantKey(string AcceptEncoding, string AcceptLanguage)
{
    public static readonly AppCacheVariantKey Empty = new(string.Empty, string.Empty);

    public int EstimateBytes() => 32 + (AcceptEncoding.Length + AcceptLanguage.Length) * 2;
}

internal static class AppCacheKeyBuilder
{
    public static bool TryBuild(
        AppEdgeRequest request,
        AppCacheOptions options,
        out AppCacheKey key,
        out string? bypassReason)
    {
        var path = AppCacheValidation.NormalizePath(request.Path);
        if (path.Length > options.MaxPathLength)
        {
            key = default;
            bypassReason = "key_too_long";
            return false;
        }

        var rawQuery = request.Http.Request.QueryString.Value;
        var querySpan = rawQuery is { Length: > 0 } && rawQuery[0] == '?' ? rawQuery.AsSpan(1) : rawQuery.AsSpan();
        if (querySpan.Length > options.MaxQueryLength)
        {
            key = default;
            bypassReason = "key_too_long";
            return false;
        }

        var sortedQuery = CanonicalizeQuery(querySpan);
        if (sortedQuery.Length > options.MaxQueryLength)
        {
            key = default;
            bypassReason = "key_too_long";
            return false;
        }

        key = new AppCacheKey(
            request.Key,
            request.Release.Release.Version,
            AppCacheValidation.NormalizeHost(request.Host),
            AppCacheValidation.NormalizeMount(request.Mount),
            request.Tenant?.Id ?? string.Empty,
            path,
            sortedQuery);
        bypassReason = null;
        return true;
    }

    public static bool TryBuildVariantKey(
        IHeaderDictionary headers,
        AppCacheVaryFlags flags,
        int maxLength,
        out AppCacheVariantKey variantKey)
    {
        if (flags == AppCacheVaryFlags.None)
        {
            variantKey = AppCacheVariantKey.Empty;
            return true;
        }

        var encoding = string.Empty;
        if ((flags & AppCacheVaryFlags.AcceptEncoding) != 0)
        {
            if (!TryNormalizeAcceptEncoding(headers.AcceptEncoding, maxLength, out encoding))
            {
                variantKey = default;
                return false;
            }
        }

        var language = string.Empty;
        if ((flags & AppCacheVaryFlags.AcceptLanguage) != 0)
        {
            if (!TryNormalizeAcceptLanguage(headers.AcceptLanguage, maxLength, out language))
            {
                variantKey = default;
                return false;
            }
        }

        variantKey = new AppCacheVariantKey(encoding, language);
        return true;
    }

    public static string CanonicalizeQuery(ReadOnlySpan<char> rawQuery)
    {
        if (rawQuery.IsEmpty)
        {
            return string.Empty;
        }

        var pairs = new List<(string Key, string Value)>();
        var remaining = rawQuery;
        while (!remaining.IsEmpty)
        {
            var amp = remaining.IndexOf('&');
            ReadOnlySpan<char> segment;
            if (amp >= 0)
            {
                segment = remaining[..amp];
                remaining = remaining[(amp + 1)..];
            }
            else
            {
                segment = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }

            if (segment.IsEmpty)
            {
                continue;
            }

            var eq = segment.IndexOf('=');
            string k;
            string v;
            if (eq >= 0)
            {
                k = DecodeQueryComponent(segment[..eq]);
                v = DecodeQueryComponent(segment[(eq + 1)..]);
            }
            else
            {
                k = DecodeQueryComponent(segment);
                v = string.Empty;
            }

            pairs.Add((k, v));
        }

        if (pairs.Count == 0)
        {
            return string.Empty;
        }

        pairs.Sort(static (a, b) =>
        {
            var byKey = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return byKey != 0 ? byKey : StringComparer.Ordinal.Compare(a.Value, b.Value);
        });

        var sb = new StringBuilder(rawQuery.Length);
        for (var i = 0; i < pairs.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('&');
            }

            sb.Append(Uri.EscapeDataString(pairs[i].Key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(pairs[i].Value));
        }

        return sb.ToString();
    }

    public static string ComputeETag(int status, string? contentType, string? contentEncoding, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> statusBytes = stackalloc byte[4];
        BitConverter.TryWriteBytes(statusBytes, status);
        hash.AppendData(statusBytes);
        if (!string.IsNullOrEmpty(contentType))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(contentType));
        }

        hash.AppendData("\0"u8);
        if (!string.IsNullOrEmpty(contentEncoding))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(contentEncoding));
        }

        hash.AppendData("\0"u8);
        hash.AppendData(body);
        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return "\"" + Convert.ToHexStringLower(digest[..16]) + "\"";
    }

    private static string DecodeQueryComponent(ReadOnlySpan<char> component)
    {
        if (component.IsEmpty)
        {
            return string.Empty;
        }

        var replaced = component.Contains('+')
            ? new string(component).Replace('+', ' ')
            : new string(component);
        if (!replaced.Contains('%'))
        {
            return replaced;
        }

        try
        {
            return Uri.UnescapeDataString(replaced);
        }
        catch (UriFormatException)
        {
            return replaced;
        }
    }

    private static bool TryNormalizeAcceptEncoding(StringValues values, int maxLength, out string normalized)
    {
        if (values.Count == 0)
        {
            normalized = string.Empty;
            return true;
        }

        var raw = CollapseValues(values, maxLength);
        if (raw is null)
        {
            normalized = string.Empty;
            return false;
        }

        if (raw.Length == 0)
        {
            normalized = string.Empty;
            return true;
        }

        if (raw.Contains(';', StringComparison.Ordinal))
        {
            normalized = raw;
            return true;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            normalized = string.Empty;
            return true;
        }

        Array.Sort(parts, StringComparer.Ordinal);
        var unique = new List<string>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i == 0 || !string.Equals(parts[i], parts[i - 1], StringComparison.Ordinal))
            {
                unique.Add(parts[i]);
            }
        }

        normalized = string.Join(',', unique);
        return normalized.Length <= maxLength;
    }

    private static bool TryNormalizeAcceptLanguage(StringValues values, int maxLength, out string normalized)
    {
        if (values.Count == 0)
        {
            normalized = string.Empty;
            return true;
        }

        var collapsed = CollapseValues(values, maxLength);
        if (collapsed is null)
        {
            normalized = string.Empty;
            return false;
        }

        normalized = collapsed;
        return true;
    }

    private static string? CollapseValues(StringValues values, int maxLength)
    {
        var sb = new StringBuilder();
        var pendingSpace = false;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(',');
                pendingSpace = false;
                if (sb.Length > maxLength)
                {
                    return null;
                }
            }

            for (var j = 0; j < value.Length; j++)
            {
                var ch = value[j];
                if (char.IsWhiteSpace(ch))
                {
                    if (sb.Length > 0 && sb[^1] != ',')
                    {
                        pendingSpace = true;
                    }

                    continue;
                }

                if (pendingSpace)
                {
                    if (ch != ',')
                    {
                        sb.Append(' ');
                        if (sb.Length > maxLength)
                        {
                            return null;
                        }
                    }

                    pendingSpace = false;
                }

                sb.Append(char.ToLowerInvariant(ch));
                if (sb.Length > maxLength)
                {
                    return null;
                }
            }
        }

        return sb.ToString();
    }
}
