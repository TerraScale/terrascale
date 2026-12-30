using System.Globalization;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal static partial class ErrorStackParser
{
    public const int MaxFrames = 64;

    public static IReadOnlyList<ErrorStackFrame> Parse(string? stack, ErrorSource source = ErrorSource.Auto)
    {
        if (string.IsNullOrWhiteSpace(stack))
        {
            return [];
        }

        var lines = SplitLines(stack);
        if (lines.Count == 0)
        {
            return [];
        }

        var frames = new List<ErrorStackFrame>(Math.Min(lines.Count, MaxFrames));
        var detectedLanguage = DetectLanguage(lines, source);

        for (var i = 0; i < lines.Count && frames.Count < MaxFrames; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (TryParseWasmBacktraceLine(trimmed, detectedLanguage, out var wasmFrame))
            {
                frames.Add(wasmFrame);
                continue;
            }

            if (TryParseRustPanicHeader(trimmed, out var rustPanicFrame))
            {
                frames.Add(rustPanicFrame);
                continue;
            }

            if (TryParseRustBacktraceLine(lines, ref i, out var rustFrame))
            {
                frames.Add(rustFrame);
                continue;
            }

            if (TryParseGoFramePair(lines, ref i, detectedLanguage, out var goFrame))
            {
                frames.Add(goFrame);
                continue;
            }

            if (TryParseJsAtLine(trimmed, detectedLanguage, source, out var jsFrame))
            {
                frames.Add(jsFrame);
                continue;
            }

            if (TryParseGeckoSafariLine(trimmed, detectedLanguage, source, out var geckoFrame))
            {
                frames.Add(geckoFrame);
            }
        }

        return frames;
    }

    private static List<string> SplitLines(string stack)
    {
        var result = new List<string>(32);
        var span = stack.AsSpan();
        var start = 0;
        for (var i = 0; i < span.Length && result.Count < 256; i++)
        {
            if (span[i] == '\n')
            {
                var end = i > start && span[i - 1] == '\r' ? i - 1 : i;
                result.Add(span[start..end].ToString());
                start = i + 1;
            }
        }

        if (start < span.Length && result.Count < 256)
        {
            var end = span[^1] == '\r' ? span.Length - 1 : span.Length;
            if (end > start)
            {
                result.Add(span[start..end].ToString());
            }
        }

        return result;
    }

    private static string DetectLanguage(List<string> lines, ErrorSource source)
    {
        if (source == ErrorSource.Browser)
        {
            return "browser";
        }

        var sawWasmBacktrace = false;
        var sawGoFile = false;
        var sawRust = false;
        var sawTinyGo = false;
        var sawBrowserUrl = false;
        var sawJs = false;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Contains("goroutine ", StringComparison.Ordinal))
            {
                return "go";
            }

            if (line.Contains("tinygo", StringComparison.OrdinalIgnoreCase))
            {
                sawTinyGo = true;
            }

            if (line.Contains("wasm backtrace:", StringComparison.OrdinalIgnoreCase))
            {
                sawWasmBacktrace = true;
            }

            if (line.Contains("panicked at ", StringComparison.Ordinal)
                || line.Contains("stack backtrace:", StringComparison.Ordinal)
                || line.Contains(".rs:", StringComparison.Ordinal)
                || line.Contains("::h", StringComparison.Ordinal))
            {
                sawRust = true;
            }

            if (line.Contains(".go:", StringComparison.Ordinal))
            {
                sawGoFile = true;
            }

            if (line.Contains("http://", StringComparison.OrdinalIgnoreCase)
                || line.Contains("https://", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[native code]", StringComparison.Ordinal))
            {
                sawBrowserUrl = true;
            }

            if (line.TrimStart().StartsWith("at ", StringComparison.Ordinal)
                || line.Contains("<eval>", StringComparison.Ordinal)
                || line.Contains("(native)", StringComparison.Ordinal))
            {
                sawJs = true;
            }
        }

        if (sawTinyGo)
        {
            return "tinygo";
        }

        if (sawRust)
        {
            return "rust";
        }

        if (sawWasmBacktrace)
        {
            return "tinygo";
        }

        if (sawGoFile)
        {
            return "go";
        }

        if (sawBrowserUrl)
        {
            return "browser";
        }

        return sawJs ? "js" : "unknown";
    }

    private static bool TryParseWasmBacktraceLine(string line, string defaultLang, out ErrorStackFrame frame)
    {
        frame = default!;
        var colon = line.IndexOf(':');
        if (colon is <= 0 or > 4)
        {
            return false;
        }

        for (var i = 0; i < colon; i++)
        {
            if (!char.IsAsciiDigit(line[i]))
            {
                return false;
            }
        }

        var rest = line[(colon + 1)..].TrimStart();
        if (!rest.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dash = rest.IndexOf(" - ", StringComparison.Ordinal);
        if (dash <= 2)
        {
            return false;
        }

        var addr = rest[..dash].Trim();
        var symbolPart = rest[(dash + 3)..].Trim();
        string? module = null;
        var bang = symbolPart.IndexOf('!');
        var rawFunc = bang >= 0 ? symbolPart[(bang + 1)..].Trim() : symbolPart;
        if (bang >= 0)
        {
            module = NormalizeModuleName(symbolPart[..bang].Trim());
        }

        if (rawFunc.StartsWith("wasm-function[", StringComparison.Ordinal) && rawFunc.EndsWith(']')
            && int.TryParse(rawFunc.AsSpan(14, rawFunc.Length - 15), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            frame = new ErrorStackFrame(rawFunc, string.Empty, null, null, false, module, "wasm", addr, ErrorScrubber.SanitizeLine(line, 256));
            return true;
        }

        var isRustSym = rawFunc.Contains("::", StringComparison.Ordinal);
        var lang = isRustSym ? "rust" : (defaultLang == "go" ? "go" : "tinygo");
        var normalizedFunc = isRustSym ? NormalizeRustSymbol(rawFunc) : NormalizeGoSymbol(rawFunc);
        var inApp = isRustSym ? IsRustInApp(normalizedFunc, string.Empty) : IsGoInApp(normalizedFunc, string.Empty);
        frame = new ErrorStackFrame(normalizedFunc, string.Empty, null, null, inApp, module, lang, addr, ErrorScrubber.SanitizeLine(line, 256));
        return true;
    }

    private static bool TryParseRustPanicHeader(string line, out ErrorStackFrame frame)
    {
        frame = default!;
        var prefix = line.StartsWith("panic at ", StringComparison.Ordinal) ? "panic at " : "panicked at ";
        var idx = line.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        var rest = line[(idx + prefix.Length)..].Trim();
        string locPart;
        if (rest.StartsWith('\''))
        {
            var comma = rest.LastIndexOf("', ", StringComparison.Ordinal);
            if (comma < 0)
            {
                return false;
            }

            locPart = rest[(comma + 3)..].Trim();
        }
        else
        {
            locPart = rest.TrimEnd(':');
        }

        if (!TrySplitFileLineCol(locPart, out var file, out var lineNum, out var colNum)
            || !file.EndsWith(".rs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normFile = NormalizeFilePath(file, "rust");
        frame = new ErrorStackFrame("<panic>", normFile, lineNum, colNum, IsRustInApp(string.Empty, normFile), null, "rust", null, ErrorScrubber.SanitizeLine(line, 256));
        return true;
    }

    private static bool TryParseRustBacktraceLine(List<string> lines, ref int index, out ErrorStackFrame frame)
    {
        frame = default!;
        var line = lines[index].Trim();
        var colon = line.IndexOf(':');
        if (colon is <= 0 or > 4)
        {
            return false;
        }

        for (var i = 0; i < colon; i++)
        {
            if (!char.IsAsciiDigit(line[i]))
            {
                return false;
            }
        }

        var sym = line[(colon + 1)..].Trim();
        if (sym.Length == 0 || sym.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!sym.Contains("::", StringComparison.Ordinal) && !sym.StartsWith("__", StringComparison.Ordinal) && !sym.StartsWith('<'))
        {
            return false;
        }

        var file = string.Empty;
        int? lineNum = null;
        int? colNum = null;
        var raw = line;

        if (index + 1 < lines.Count)
        {
            var nextTrim = lines[index + 1].Trim();
            if (nextTrim.StartsWith("at ", StringComparison.Ordinal)
                && TrySplitFileLineCol(nextTrim[3..].Trim(), out var parsedFile, out var l, out var c))
            {
                file = NormalizeFilePath(parsedFile, "rust");
                lineNum = l;
                colNum = c;
                raw = $"{line} {nextTrim}";
                index++;
            }
        }

        var normalizedFunc = NormalizeRustSymbol(sym);
        frame = new ErrorStackFrame(normalizedFunc, file, lineNum, colNum, IsRustInApp(normalizedFunc, file), null, "rust", null, ErrorScrubber.SanitizeLine(raw, 256));
        return true;
    }

    private static bool TryParseGoFramePair(List<string> lines, ref int index, string detectedLang, out ErrorStackFrame frame)
    {
        frame = default!;
        if (index + 1 >= lines.Count)
        {
            return false;
        }

        var funcLine = lines[index].Trim();
        var locLine = lines[index + 1].Trim();
        if (funcLine.Length == 0
            || funcLine.StartsWith("goroutine ", StringComparison.Ordinal)
            || funcLine.StartsWith("panic:", StringComparison.Ordinal)
            || !locLine.Contains(".go:", StringComparison.Ordinal))
        {
            return false;
        }

        var spaceOffset = locLine.IndexOf(" +0x", StringComparison.Ordinal);
        var fileLoc = spaceOffset > 0 ? locLine[..spaceOffset].Trim() : locLine;
        if (!TrySplitFileLineCol(fileLoc, out var rawFile, out var lineNum, out var colNum))
        {
            return false;
        }

        var cleanFunc = funcLine;
        if (cleanFunc.StartsWith("created by ", StringComparison.Ordinal))
        {
            cleanFunc = cleanFunc[11..].Trim();
            var inIdx = cleanFunc.IndexOf(" in goroutine ", StringComparison.Ordinal);
            if (inIdx > 0)
            {
                cleanFunc = cleanFunc[..inIdx].Trim();
            }
        }

        var normalizedFunc = NormalizeGoSymbol(cleanFunc);
        var lang = detectedLang == "tinygo" || rawFile.Contains("tinygo", StringComparison.OrdinalIgnoreCase) ? "tinygo" : "go";
        var normFile = NormalizeFilePath(rawFile, lang);
        index++;
        frame = new ErrorStackFrame(normalizedFunc, normFile, lineNum, colNum, IsGoInApp(normalizedFunc, normFile), null, lang, null, ErrorScrubber.SanitizeLine($"{funcLine} ({locLine})", 256));
        return true;
    }

    private static bool TryParseJsAtLine(string line, string detectedLang, ErrorSource source, out ErrorStackFrame frame)
    {
        frame = default!;
        if (!line.StartsWith("at ", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = line[3..].Trim();
        if (rest.Length == 0)
        {
            return false;
        }

        var funcName = "<anonymous>";
        string locPart;
        var openParen = rest.LastIndexOf('(');
        if (openParen >= 0 && rest.EndsWith(')'))
        {
            funcName = rest[..openParen].Trim();
            locPart = rest[(openParen + 1)..^1].Trim();
        }
        else
        {
            locPart = rest;
        }

        if (funcName.StartsWith("async ", StringComparison.Ordinal))
        {
            funcName = funcName[6..].Trim();
        }

        if (funcName.StartsWith("new ", StringComparison.Ordinal))
        {
            funcName = funcName[4..].Trim();
        }

        if (string.IsNullOrEmpty(funcName))
        {
            funcName = "<anonymous>";
        }

        var isBrowser = source == ErrorSource.Browser
            || detectedLang == "browser"
            || locPart.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || locPart.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || locPart.Contains("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || locPart.Contains("moz-extension://", StringComparison.OrdinalIgnoreCase);

        var lang = isBrowser ? "browser" : "js";
        string normFile;
        int? lineNum = null;
        int? colNum = null;

        if (locPart is "native" or "<native>" or "[native code]")
        {
            normFile = "[native]";
        }
        else if (TrySplitFileLineCol(locPart, out var rawFile, out var l, out var c))
        {
            normFile = NormalizeFilePath(rawFile, lang);
            lineNum = l;
            colNum = c;
        }
        else
        {
            normFile = NormalizeFilePath(locPart, lang);
        }

        var normalizedFunc = NormalizeJsSymbol(funcName);
        frame = new ErrorStackFrame(normalizedFunc, normFile, lineNum, colNum, IsJsInApp(normalizedFunc, normFile, lang), null, lang, null, ErrorScrubber.SanitizeLine(line, 256));
        return true;
    }

    private static bool TryParseGeckoSafariLine(string line, string detectedLang, ErrorSource source, out ErrorStackFrame frame)
    {
        frame = default!;
        var at = line.IndexOf('@');
        if (at < 0)
        {
            return false;
        }

        var left = line[..at].Trim();
        var right = line[(at + 1)..].Trim();
        if (right.Length == 0)
        {
            return false;
        }

        var looksLikeStackLoc = right == "[native code]"
            || right.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || right.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || right.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || right.StartsWith('/')
            || right.Contains(".js:", StringComparison.OrdinalIgnoreCase)
            || right.Contains(".mjs:", StringComparison.OrdinalIgnoreCase)
            || right.Contains(".ts:", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeStackLoc)
        {
            return false;
        }

        var funcName = string.IsNullOrEmpty(left) ? "<anonymous>" : NormalizeJsSymbol(left);
        var lang = source == ErrorSource.Browser || right.StartsWith("http", StringComparison.OrdinalIgnoreCase) || right == "[native code]"
            ? "browser"
            : (detectedLang == "unknown" ? "browser" : detectedLang);

        string normFile;
        int? lineNum = null;
        int? colNum = null;

        if (right == "[native code]")
        {
            normFile = "[native]";
        }
        else if (TrySplitFileLineCol(right, out var rawFile, out var l, out var c))
        {
            normFile = NormalizeFilePath(rawFile, lang);
            lineNum = l;
            colNum = c;
        }
        else
        {
            normFile = NormalizeFilePath(right, lang);
        }

        frame = new ErrorStackFrame(funcName, normFile, lineNum, colNum, IsJsInApp(funcName, normFile, lang), null, lang, null, ErrorScrubber.SanitizeLine(line, 256));
        return true;
    }

    internal static bool TrySplitFileLineCol(string input, out string file, out int? line, out int? col)
    {
        file = input;
        line = null;
        col = null;
        var work = input.Trim();
        var lastColon = work.LastIndexOf(':');
        if (lastColon <= 0 || lastColon == work.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(work.AsSpan(lastColon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var lastNum))
        {
            return false;
        }

        var beforeLast = work[..lastColon];
        var prevColon = beforeLast.LastIndexOf(':');
        if (prevColon > 0 && int.TryParse(beforeLast.AsSpan(prevColon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prevNum))
        {
            file = beforeLast[..prevColon];
            line = prevNum;
            col = lastNum;
            return file.Length > 0;
        }

        file = beforeLast;
        line = lastNum;
        return file.Length > 0;
    }
}
