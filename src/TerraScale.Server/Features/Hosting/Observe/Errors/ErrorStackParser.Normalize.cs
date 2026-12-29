using TerraScale.Server.Features.Hosting.Observe.Symbols;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal static partial class ErrorStackParser
{
    internal static string NormalizeGoSymbol(string raw)
    {
        var s = raw.Trim();
        var paren = FindGoArgStart(s);
        if (paren > 0)
        {
            s = s[..paren];
        }

        var bracketOpen = s.IndexOf('[');
        if (bracketOpen > 0)
        {
            var bracketClose = s.LastIndexOf(']');
            if (bracketClose > bracketOpen)
            {
                s = string.Concat(s.AsSpan(0, bracketOpen), "[...]", s.AsSpan(bracketClose + 1));
            }
        }

        var atVer = s.IndexOf('@');
        if (atVer > 0)
        {
            var slashAfter = s.IndexOf('/', atVer);
            if (slashAfter > atVer)
            {
                s = string.Concat(s.AsSpan(0, atVer), s.AsSpan(slashAfter));
            }
        }

        return ErrorScrubber.SanitizeLine(s, 180);
    }

    internal static string NormalizeRustSymbol(string raw)
    {
        var s = raw.Trim();
        var hashIdx = s.LastIndexOf("::h", StringComparison.Ordinal);
        if (hashIdx > 0 && s.Length - (hashIdx + 3) == 16 && IsAllHex(s.AsSpan(hashIdx + 3)))
        {
            s = s[..hashIdx];
        }

        return ErrorScrubber.SanitizeLine(s, 180);
    }

    internal static string NormalizeJsSymbol(string raw)
    {
        var s = raw.Trim();
        if (s is "global code" or "<eval>" or "eval code" or "anonymous")
        {
            return "<anonymous>";
        }

        if (s.StartsWith("Object.", StringComparison.Ordinal) && s.Length > 7)
        {
            s = s[7..];
        }

        if (s.StartsWith("Module.", StringComparison.Ordinal) && s.Length > 7)
        {
            s = s[7..];
        }

        return ErrorScrubber.SanitizeLine(s, 128);
    }

    internal static string NormalizeModuleName(string raw)
    {
        var s = raw.Trim();
        if (s is "<unknown>" or "<unnamed>" or "")
        {
            return string.Empty;
        }

        var slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        if (slash >= 0 && slash + 1 < s.Length)
        {
            s = s[(slash + 1)..];
        }

        return ErrorScrubber.SanitizeLine(s, 64);
    }

    internal static string NormalizeFilePath(string raw, string language)
    {
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        s = s.Replace('\\', '/');

        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
            var afterScheme = s[(schemeEnd + 3)..];
            var slash = afterScheme.IndexOf('/');
            s = slash >= 0 ? afterScheme[slash..] : "/";
        }
        else if (s.StartsWith("webpack://", StringComparison.OrdinalIgnoreCase))
        {
            s = s[10..].TrimStart('/');
            var slash = s.IndexOf('/');
            if (slash > 0 && s[..slash] == ".")
            {
                s = s[(slash + 1)..];
            }
        }
        else if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            s = s[7..];
        }

        var q = s.IndexOf('?');
        if (q >= 0)
        {
            s = s[..q];
        }

        var hash = s.IndexOf('#');
        if (hash >= 0)
        {
            s = s[..hash];
        }

        s = StripVersionedAssetPrefix(s);
        s = StripWorkspacePrefix(s, language);
        s = NormalizeHashedAssetFilename(s);
        return ErrorScrubber.SanitizeLine(s, 200);
    }

    private static int FindGoArgStart(string s)
    {
        for (var i = s.Length - 1; i >= 0; i--)
        {
            if (s[i] == '(' && (i == 0 || s[i - 1] != '.'))
            {
                return i;
            }
        }

        return -1;
    }

    private static string StripVersionedAssetPrefix(string path)
    {
        var idx = path.IndexOf("/v/", StringComparison.Ordinal);
        if (idx < 0)
        {
            return path;
        }

        var verStart = idx + 3;
        var nextSlash = path.IndexOf('/', verStart);
        if (nextSlash > verStart && nextSlash - verStart >= 8 && IsAllHex(path.AsSpan(verStart, nextSlash - verStart)))
        {
            return string.Concat(path.AsSpan(0, idx), path.AsSpan(nextSlash));
        }

        return path;
    }

    private static string StripWorkspacePrefix(string path, string language)
    {
        var s = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;

        if (language == "rust")
        {
            var rustcIdx = s.IndexOf("/rustc/", StringComparison.Ordinal);
            if (rustcIdx >= 0)
            {
                var afterCommit = s.IndexOf('/', rustcIdx + 7);
                if (afterCommit > 0)
                {
                    return "rustc/" + s[(afterCommit + 1)..];
                }
            }

            var cargoIdx = s.IndexOf("/cargo/registry/src/", StringComparison.Ordinal);
            if (cargoIdx >= 0)
            {
                var afterReg = s.IndexOf('/', cargoIdx + 20);
                if (afterReg > 0)
                {
                    return "cargo/" + s[(afterReg + 1)..];
                }
            }
        }

        if (language is "go" or "tinygo")
        {
            var goModIdx = s.IndexOf("/pkg/mod/", StringComparison.Ordinal);
            if (goModIdx >= 0)
            {
                var modRel = s[(goModIdx + 9)..];
                var atIdx = modRel.IndexOf('@');
                if (atIdx > 0)
                {
                    var slashIdx = modRel.IndexOf('/', atIdx);
                    if (slashIdx > atIdx)
                    {
                        modRel = string.Concat(modRel.AsSpan(0, atIdx), modRel.AsSpan(slashIdx));
                    }
                }

                return "gomod/" + modRel;
            }

            var goStdIdx = s.IndexOf("/go/src/", StringComparison.Ordinal);
            if (goStdIdx >= 0)
            {
                return "gostd/" + s[(goStdIdx + 8)..];
            }

            var tinyStdIdx = s.IndexOf("/tinygo/src/", StringComparison.Ordinal);
            if (tinyStdIdx >= 0)
            {
                return "tinygo/" + s[(tinyStdIdx + 12)..];
            }
        }

        string[] roots = ["/src/", "/app/", "/internal/", "/pkg/", "/cmd/", "/dist/", "/assets/", "/static/"];
        if (s.StartsWith("/home/", StringComparison.Ordinal)
            || s.StartsWith("/Users/", StringComparison.Ordinal)
            || s.StartsWith("/workspace/", StringComparison.Ordinal)
            || s.StartsWith("/build/", StringComparison.Ordinal)
            || s.StartsWith("/tmp/", StringComparison.Ordinal)
            || (s.Length > 2 && char.IsAsciiLetter(s[0]) && s[1] == ':'))
        {
            for (var r = 0; r < roots.Length; r++)
            {
                var idx = s.IndexOf(roots[r], StringComparison.Ordinal);
                if (idx >= 0)
                {
                    return s[(idx + 1)..];
                }
            }

            var lastSlash = s.LastIndexOf('/');
            if (lastSlash > 0)
            {
                var prevSlash = s.LastIndexOf('/', lastSlash - 1);
                return prevSlash >= 0 ? s[(prevSlash + 1)..] : s[(lastSlash + 1)..];
            }
        }

        return s;
    }

    private static string NormalizeHashedAssetFilename(string path)
    {
        if (!path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var slash = path.LastIndexOf('/');
        var dir = slash >= 0 ? path[..(slash + 1)] : string.Empty;
        var file = slash >= 0 ? path[(slash + 1)..] : path;
        var lastDot = file.LastIndexOf('.');
        if (lastDot <= 0)
        {
            return path;
        }

        var ext = file[lastDot..];
        var stem = file[..lastDot];

        var prevDot = stem.LastIndexOf('.');
        if (prevDot > 0 && IsBundleHash(stem.AsSpan(prevDot + 1)))
        {
            return string.Concat(dir, stem.AsSpan(0, prevDot), ".<hash>", ext);
        }

        var dash = stem.LastIndexOf('-');
        if (dash > 0 && IsBundleHash(stem.AsSpan(dash + 1)))
        {
            return string.Concat(dir, stem.AsSpan(0, dash), "-<hash>", ext);
        }

        return path;
    }

    private static bool IsBundleHash(ReadOnlySpan<char> span)
    {
        if (span.Length is < 6 or > 32)
        {
            return false;
        }

        if (span.Length >= 8 && IsAllHex(span))
        {
            return true;
        }

        var hasDigit = false;
        var hasLetter = false;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
            else if (char.IsAsciiLetter(c))
            {
                hasLetter = true;
            }
            else
            {
                return false;
            }
        }

        return hasDigit && hasLetter;
    }

    private static bool IsGoInApp(string func, string file) =>
        SymbolPathRules.IsInApp(file, func)
        && !file.StartsWith("gostd/", StringComparison.Ordinal)
        && !file.StartsWith("tinygo/", StringComparison.Ordinal)
        && !file.StartsWith("gomod/github.com/TerraScale/", StringComparison.Ordinal)
        && !func.StartsWith("runtime.", StringComparison.Ordinal)
        && !func.StartsWith("runtime/", StringComparison.Ordinal)
        && !func.StartsWith("syscall.", StringComparison.Ordinal)
        && !func.StartsWith("reflect.", StringComparison.Ordinal)
        && !func.StartsWith("internal/", StringComparison.Ordinal)
        && !func.StartsWith("net/http.", StringComparison.Ordinal)
        && !func.StartsWith("encoding/json.", StringComparison.Ordinal)
        && !func.StartsWith("github.com/TerraScale/", StringComparison.Ordinal)
        && !func.StartsWith("__wasm", StringComparison.Ordinal);

    private static bool IsRustInApp(string func, string file) =>
        SymbolPathRules.IsInApp(file, func)
        && !file.StartsWith("rustc/", StringComparison.Ordinal)
        && !file.StartsWith("cargo/terrascale-guest", StringComparison.Ordinal)
        && !func.StartsWith("std::", StringComparison.Ordinal)
        && !func.StartsWith("core::", StringComparison.Ordinal)
        && !func.StartsWith("alloc::", StringComparison.Ordinal)
        && !func.StartsWith("panic_", StringComparison.Ordinal)
        && !func.StartsWith("__rust_", StringComparison.Ordinal)
        && !func.StartsWith("__wasm", StringComparison.Ordinal)
        && !func.StartsWith("terrascale_guest::", StringComparison.Ordinal)
        && !func.StartsWith("serde", StringComparison.Ordinal);

    private static bool IsJsInApp(string func, string file, string lang) =>
        SymbolPathRules.IsInApp(file, func)
        && file is not ("[native]" or "<input>" or "<anonymous>" or "")
        && !file.Contains("node_modules/", StringComparison.OrdinalIgnoreCase)
        && !file.Contains("/_ts/o.js", StringComparison.OrdinalIgnoreCase)
        && !file.Contains("chrome-extension://", StringComparison.OrdinalIgnoreCase)
        && !file.Contains("moz-extension://", StringComparison.OrdinalIgnoreCase)
        && !file.Contains("@terrascale/", StringComparison.OrdinalIgnoreCase)
        && !(lang == "js" && func is "__webpack_require__" or "__vite_ssr_import__" or "apply");

    private static bool IsAllHex(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')))
            {
                return false;
            }
        }

        return true;
    }
}
