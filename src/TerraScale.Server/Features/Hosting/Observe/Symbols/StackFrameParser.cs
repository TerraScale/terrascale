using System.Globalization;
using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public static partial class StackFrameParser
{
    public static (List<RawStackFrame> Frames, bool Truncated) Parse(string? rawStack)
    {
        var frames = new List<RawStackFrame>();
        if (string.IsNullOrWhiteSpace(rawStack))
        {
            return (frames, false);
        }

        var text = rawStack.Length > AppSymbolLimits.MaxStackTextBytes
            ? rawStack[..AppSymbolLimits.MaxStackTextBytes]
            : rawStack;
        var lines = text.Split('\n');
        var truncated = rawStack.Length > AppSymbolLimits.MaxStackTextBytes;
        string? pendingGoFunc = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i].TrimEnd('\r');
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                pendingGoFunc = null;
                continue;
            }

            if (frames.Count >= AppSymbolLimits.MaxInputFrames)
            {
                truncated = true;
                break;
            }

            if (TryParseWasmBacktraceLine(trimmed, out var wasmFrame))
            {
                pendingGoFunc = null;
                frames.Add(wasmFrame);
                continue;
            }

            if (TryParseV8Frame(trimmed, out var v8Frame))
            {
                pendingGoFunc = null;
                frames.Add(v8Frame);
                continue;
            }

            if (TryParseGeckoFrame(trimmed, out var geckoFrame))
            {
                pendingGoFunc = null;
                frames.Add(geckoFrame);
                continue;
            }

            if (TryParseGoFileLine(trimmed, pendingGoFunc, out var goFrame))
            {
                pendingGoFunc = null;
                frames.Add(goFrame);
                continue;
            }

            if (TryParseRustPanicLine(trimmed, out var rustFrame))
            {
                pendingGoFunc = null;
                frames.Add(rustFrame);
                continue;
            }

            if (LooksLikeGoFuncLine(trimmed))
            {
                pendingGoFunc = StripGoArgs(trimmed);
            }
            else
            {
                pendingGoFunc = null;
            }
        }

        return (frames, truncated);
    }

    private static bool TryParseWasmBacktraceLine(string line, out RawStackFrame frame)
    {
        var match = WasmBacktraceRegex().Match(line);
        if (!match.Success)
        {
            frame = null!;
            return false;
        }

        var hex = match.Groups["offset"].Value;
        long? offset = long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedOffset)
            ? parsedOffset
            : null;
        var funcRaw = match.Groups["func"].Value.Trim();
        var trailingDot = funcRaw.IndexOf(". Exit Code:", StringComparison.Ordinal);
        if (trailingDot >= 0)
        {
            funcRaw = funcRaw[..trailingDot].Trim();
        }

        if (funcRaw.EndsWith('.'))
        {
            funcRaw = funcRaw[..^1];
        }

        int? funcIdx = null;
        var idxMatch = WasmFuncIndexRegex().Match(funcRaw);
        if (idxMatch.Success && int.TryParse(idxMatch.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedIdx))
        {
            funcIdx = parsedIdx;
        }

        frame = new RawStackFrame(
            Function: funcIdx is null ? funcRaw : null,
            File: null,
            Line: null,
            Column: null,
            WasmOffset: offset,
            WasmFunctionIndex: funcIdx,
            Raw: SymbolPathRules.TruncateRaw(line),
            Source: AppSymbolSource.Wasm);
        return true;
    }

    private static bool TryParseV8Frame(string line, out RawStackFrame frame)
    {
        var match = V8WithFuncRegex().Match(line);
        string? func = null;
        string file;
        string lineStr;
        string colStr;
        if (match.Success)
        {
            func = match.Groups["func"].Value.Trim();
            file = match.Groups["file"].Value.Trim();
            lineStr = match.Groups["line"].Value;
            colStr = match.Groups["col"].Value;
        }
        else
        {
            match = V8BareRegex().Match(line);
            if (!match.Success)
            {
                frame = null!;
                return false;
            }

            file = match.Groups["file"].Value.Trim();
            lineStr = match.Groups["line"].Value;
            colStr = match.Groups["col"].Value;
        }

        if (!int.TryParse(lineStr, NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum)
            || !int.TryParse(colStr, NumberStyles.None, CultureInfo.InvariantCulture, out var colNum))
        {
            frame = null!;
            return false;
        }

        var isGuestJs = file == "index.js";
        frame = new RawStackFrame(
            Function: func,
            File: SymbolPathRules.CleanSourcePath(file),
            Line: lineNum,
            Column: colNum,
            WasmOffset: null,
            WasmFunctionIndex: null,
            Raw: SymbolPathRules.TruncateRaw(line),
            Source: isGuestJs ? AppSymbolSource.GuestJs : AppSymbolSource.BrowserJs);
        return true;
    }

    private static bool TryParseGeckoFrame(string line, out RawStackFrame frame)
    {
        var match = GeckoRegex().Match(line);
        if (!match.Success)
        {
            frame = null!;
            return false;
        }

        var func = match.Groups["func"].Value.Trim();
        var file = match.Groups["file"].Value.Trim();
        if (string.IsNullOrEmpty(file)
            || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum)
            || !int.TryParse(match.Groups["col"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var colNum))
        {
            frame = null!;
            return false;
        }

        var isGuestJs = file == "index.js";
        frame = new RawStackFrame(
            Function: string.IsNullOrEmpty(func) ? null : func,
            File: SymbolPathRules.CleanSourcePath(file),
            Line: lineNum,
            Column: colNum,
            WasmOffset: null,
            WasmFunctionIndex: null,
            Raw: SymbolPathRules.TruncateRaw(line),
            Source: isGuestJs ? AppSymbolSource.GuestJs : AppSymbolSource.BrowserJs);
        return true;
    }

    private static bool TryParseGoFileLine(string line, string? pendingFunc, out RawStackFrame frame)
    {
        var match = GoFileLineRegex().Match(line);
        if (!match.Success
            || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum))
        {
            frame = null!;
            return false;
        }

        var file = SymbolPathRules.CleanSourcePath(match.Groups["file"].Value.Trim());
        frame = new RawStackFrame(
            Function: pendingFunc,
            File: file,
            Line: lineNum,
            Column: null,
            WasmOffset: null,
            WasmFunctionIndex: null,
            Raw: SymbolPathRules.TruncateRaw(line),
            Source: AppSymbolSource.GoRuntime);
        return true;
    }

    private static bool TryParseRustPanicLine(string line, out RawStackFrame frame)
    {
        var match = RustPanicRegex().Match(line);
        if (!match.Success
            || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum)
            || !int.TryParse(match.Groups["col"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var colNum))
        {
            frame = null!;
            return false;
        }

        frame = new RawStackFrame(
            Function: null,
            File: SymbolPathRules.CleanSourcePath(match.Groups["file"].Value.Trim()),
            Line: lineNum,
            Column: colNum,
            WasmOffset: null,
            WasmFunctionIndex: null,
            Raw: SymbolPathRules.TruncateRaw(line),
            Source: AppSymbolSource.RustPanic);
        return true;
    }

    private static bool LooksLikeGoFuncLine(string line) =>
        !line.StartsWith("goroutine ", StringComparison.Ordinal)
        && line.EndsWith(')')
        && line.Contains('(')
        && !line.StartsWith("at ", StringComparison.Ordinal);

    private static string StripGoArgs(string line)
    {
        var idx = line.IndexOf('(');
        return idx > 0 ? line[..idx] : line;
    }

    [GeneratedRegex(@"^\d+:\s*0x(?<offset>[0-9a-fA-F]+)\s*-\s*[^!]+!(?<func>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex WasmBacktraceRegex();

    [GeneratedRegex(@"^(?:<wasm function (?<index>\d+)>|wasm-function\[(?<index>\d+)\])$", RegexOptions.CultureInvariant)]
    private static partial Regex WasmFuncIndexRegex();

    [GeneratedRegex(@"^at\s+(?<func>[^\s(]+(?:\s+[^\s(]+)?)\s+\((?<file>[^()]+):(?<line>\d+):(?<col>\d+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex V8WithFuncRegex();

    [GeneratedRegex(@"^at\s+(?<file>[^\s()]+):(?<line>\d+):(?<col>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex V8BareRegex();

    [GeneratedRegex(@"^(?<func>[^@\s]*)@(?<file>[^\s:]+(?::[^\s]+)?):(?<line>\d+):(?<col>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex GeckoRegex();

    [GeneratedRegex(@"^(?<file>.+\.go):(?<line>\d+)(?:\s+\+0x[0-9a-fA-F]+(?: fp=0x[0-9a-fA-F]+ sp=0x[0-9a-fA-F]+ pc=0x[0-9a-fA-F]+)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex GoFileLineRegex();

    [GeneratedRegex(@"panic(?:ked)? at\s+(?:'.*',\s+)?(?<file>[^\s:]+\.rs):(?<line>\d+):(?<col>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex RustPanicRegex();
}
