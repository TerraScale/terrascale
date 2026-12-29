using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using Microsoft.Extensions.Primitives;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal enum AppAssetEncoding
{
    Identity,
    Gzip,
    Brotli,
}

internal static class AppAssetContentTypes
{
    internal const string SvgCsp = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    internal const string HtmlCsp = "base-uri 'self'; object-src 'none'; frame-ancestors 'none'";

    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly SearchValues<char> Base64UrlChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");

    private static readonly FrozenDictionary<string, string> ByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".xhtml"] = "application/xhtml+xml; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".cjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".webmanifest"] = "application/manifest+json; charset=utf-8",
        [".wasm"] = "application/wasm",
        [".xml"] = "application/xml; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".bmp"] = "image/bmp",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".eot"] = "application/vnd.ms-fontobject",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".br"] = "application/octet-stream",
        [".mp3"] = "audio/mpeg",
        [".ogg"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".m4a"] = "audio/mp4",
        [".flac"] = "audio/flac",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".ogv"] = "video/ogg",
        [".mov"] = "video/quicktime",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static string Resolve(string path, string? declared)
    {
        var candidate = declared?.Trim();
        if (string.IsNullOrEmpty(candidate) || string.Equals(candidate, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            var ext = GetExtension(path);
            if (!ext.IsEmpty && ByExtension.TryGetValue(ext.ToString(), out var mapped))
            {
                return mapped;
            }

            return string.IsNullOrEmpty(candidate) ? "application/octet-stream" : candidate;
        }

        if (!candidate.Contains("charset=", StringComparison.OrdinalIgnoreCase) && NeedsUtf8Charset(candidate))
        {
            return candidate + "; charset=utf-8";
        }

        return candidate;
    }

    public static bool IsHtml(string contentType)
    {
        var media = MediaType(contentType);
        return media.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSvg(string contentType) =>
        MediaType(contentType).Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase);

    public static bool IsCompressible(string contentType)
    {
        var media = MediaType(contentType);
        if (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return media.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/x-javascript", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/ecmascript", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/wasm", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
            || media.Equals("font/ttf", StringComparison.OrdinalIgnoreCase)
            || media.Equals("font/otf", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/vnd.ms-fontobject", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsContentHashed(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path.AsSpan(slash + 1) : path.AsSpan();
        if (name.IsEmpty)
        {
            return false;
        }

        if (name.EndsWith(".map", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
        {
            name = name[..^4];
        }

        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        if (stem.Length < 8)
        {
            return false;
        }

        if (stem.Length is >= 32 and <= 64 && IsHexHashToken(stem, requireLetter: stem.Length < 40))
        {
            return true;
        }

        var sep = stem.LastIndexOfAny('.', '-');
        if (sep <= 0 || sep == stem.Length - 1)
        {
            return false;
        }

        var token = stem[(sep + 1)..];
        if (token.Length is >= 8 and <= 64 && IsHexHashToken(token, requireLetter: token.Length < 16))
        {
            return true;
        }

        return token.Length is >= 8 and <= 22 && IsMixedBase64UrlHash(token);
    }

    public static bool IsVersionQuery(IQueryCollection query, out string version)
    {
        if (query.TryGetValue("v", out var vValues) && vValues.Count == 1 && AppOrigins.IsValidVersion(vValues[0]))
        {
            version = vValues[0]!;
            return true;
        }

        if (query.TryGetValue("version", out var verValues) && verValues.Count == 1 && AppOrigins.IsValidVersion(verValues[0]))
        {
            version = verValues[0]!;
            return true;
        }

        version = string.Empty;
        return false;
    }

    public static AppAssetEncoding NegotiateEncoding(StringValues acceptEncoding)
    {
        if (acceptEncoding.Count == 0)
        {
            return AppAssetEncoding.Identity;
        }

        double? brQ = null;
        double? gzipQ = null;
        double? identityQ = null;
        double? starQ = null;

        for (var i = 0; i < acceptEncoding.Count; i++)
        {
            var header = acceptEncoding[i];
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            foreach (var partRange in header.AsSpan().Split(','))
            {
                var part = header.AsSpan(partRange).Trim();
                if (part.IsEmpty)
                {
                    continue;
                }

                var semi = part.IndexOf(';');
                var token = (semi >= 0 ? part[..semi] : part).Trim();
                var q = 1.0;
                if (semi >= 0 && !TryParseQuality(part[(semi + 1)..], out q))
                {
                    continue;
                }

                if (token.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    brQ = brQ is { } prev ? Math.Max(prev, q) : q;
                }
                else if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase) || token.Equals("x-gzip", StringComparison.OrdinalIgnoreCase))
                {
                    gzipQ = gzipQ is { } prev ? Math.Max(prev, q) : q;
                }
                else if (token.Equals("identity", StringComparison.OrdinalIgnoreCase))
                {
                    identityQ = identityQ is { } prev ? Math.Max(prev, q) : q;
                }
                else if (token is "*")
                {
                    starQ = starQ is { } prev ? Math.Max(prev, q) : q;
                }
            }
        }

        var effBr = brQ ?? starQ ?? 0.0;
        var effGzip = gzipQ ?? starQ ?? 0.0;
        var effIdentity = identityQ ?? starQ ?? 0.0001;

        if (effBr > 0 && effBr >= effGzip && effBr >= effIdentity)
        {
            return AppAssetEncoding.Brotli;
        }

        if (effGzip > 0 && effGzip >= effIdentity)
        {
            return AppAssetEncoding.Gzip;
        }

        return AppAssetEncoding.Identity;
    }

    public static string HeaderValue(AppAssetEncoding encoding) => encoding switch
    {
        AppAssetEncoding.Brotli => "br",
        AppAssetEncoding.Gzip => "gzip",
        AppAssetEncoding.Identity => string.Empty,
        _ => string.Empty,
    };

    private static bool TryParseQuality(ReadOnlySpan<char> parameters, out double q)
    {
        q = 1.0;
        foreach (var paramRange in parameters.Split(';'))
        {
            var param = parameters[paramRange].Trim();
            if (param.IsEmpty)
            {
                continue;
            }

            var eq = param.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            var key = param[..eq].Trim();
            if (!key.Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var val = param[(eq + 1)..].Trim();
            if (!double.TryParse(val, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                || parsed is < 0.0 or > 1.0
                || double.IsNaN(parsed))
            {
                return false;
            }

            q = parsed;
            return true;
        }

        return true;
    }

    private static bool NeedsUtf8Charset(string contentType)
    {
        var media = MediaType(contentType);
        return media.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || media.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> MediaType(string contentType)
    {
        var span = contentType.AsSpan().Trim();
        var semi = span.IndexOf(';');
        return semi >= 0 ? span[..semi].Trim() : span;
    }

    private static ReadOnlySpan<char> GetExtension(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path.AsSpan(slash + 1) : path.AsSpan();
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? ReadOnlySpan<char>.Empty : name[dot..];
    }

    private static bool IsHexHashToken(ReadOnlySpan<char> token, bool requireLetter)
    {
        if (token.ContainsAnyExcept(HexChars))
        {
            return false;
        }

        var hasDigit = false;
        var hasLetter = false;
        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i];
            if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
            else
            {
                hasLetter = true;
            }
        }

        return hasDigit && (!requireLetter || hasLetter);
    }

    private static bool IsMixedBase64UrlHash(ReadOnlySpan<char> token)
    {
        if (token.ContainsAnyExcept(Base64UrlChars))
        {
            return false;
        }

        var digits = 0;
        var hasUpper = false;
        var hasLower = false;
        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (char.IsAsciiLetterUpper(c))
            {
                hasUpper = true;
            }
            else if (char.IsAsciiLetterLower(c))
            {
                hasLower = true;
            }
        }

        return hasUpper && hasLower && digits >= 2;
    }
}
