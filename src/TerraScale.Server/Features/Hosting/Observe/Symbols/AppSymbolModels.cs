using System.Text.Json.Serialization;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public static class AppSymbolLimits
{
    public const int MaxSymbolFileBytes = 32 * 1024 * 1024;
    public const int MaxSymbolBundleBytes = 64 * 1024 * 1024;
    public const int MaxSymbolsPerRelease = 64;
    public const int MaxSymbolIndexBytes = 256 * 1024;
    public const int MaxTargetLength = 512;
    public const int MaxSourceMapSegments = 2_000_000;
    public const int MaxSourceMapLines = 500_000;
    public const int MaxSourceMapSources = 10_000;
    public const int MaxSourceMapNames = 200_000;
    public const int MaxSourceMapDepth = 8;
    public const int MaxSourceContextLines = 5;
    public const int MaxSourceContextLineChars = 512;
    public const int MaxDwarfDies = 250_000;
    public const int MaxDwarfLineOps = 2_000_000;
    public const int MaxDwarfInlinedDepth = 16;
    public const int MaxDwarfUnits = 4_096;
    public const int MaxWasmFunctions = 500_000;
    public const int MaxWasmCustomSections = 64;
    public const int MaxInputFrames = 64;
    public const int MaxOutputFrames = 128;
    public const int MaxRawFrameLength = 1024;
    public const int MaxStackTextBytes = 256 * 1024;
    public const int MaxCacheEntries = 32;
    public static readonly TimeSpan MaxSourceMapParseTime = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan MaxDwarfParseTime = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan MaxSymbolicationTime = TimeSpan.FromMilliseconds(2000);
}

[JsonConverter(typeof(JsonStringEnumConverter<AppSymbolKind>))]
public enum AppSymbolKind
{
    Wasm,
    GuestSourceMap,
    BrowserSourceMap,
}

[JsonConverter(typeof(JsonStringEnumConverter<AppSymbolSource>))]
public enum AppSymbolSource
{
    Unknown,
    Wasm,
    GuestJs,
    BrowserJs,
    GoRuntime,
    RustPanic,
}

public sealed record RawStackFrame(
    string? Function,
    string? File,
    int? Line,
    int? Column,
    long? WasmOffset,
    int? WasmFunctionIndex,
    string Raw,
    AppSymbolSource Source = AppSymbolSource.Unknown);

public sealed record SymbolSourceContext(
    int StartLine,
    IReadOnlyList<string> Lines,
    int HighlightIndex);

public sealed record SymbolicatedFrame(
    string? Function,
    string? File,
    int? Line,
    int? Column,
    bool InApp,
    bool Inlined,
    bool Symbolicated,
    string Raw,
    SymbolSourceContext? Context = null,
    string? Hint = null);

public sealed record SymbolicationResponse(
    IReadOnlyList<SymbolicatedFrame> Frames,
    bool HasSymbols,
    bool Truncated,
    string? Hint = null);

public sealed record AppSymbolEntry(
    AppSymbolKind Kind,
    string Target,
    string Sha256,
    long Bytes);

public sealed record AppReleaseSymbols(
    AppKey Key,
    string Version,
    IReadOnlyList<AppSymbolEntry> Symbols,
    DateTimeOffset CreatedAt);

public sealed record PutReleaseSymbolsRequest(IReadOnlyList<AppSymbolEntry> Symbols);

public sealed record SymbolParseFailure(string Code, string Message);

public readonly union AppReleaseSymbolsResult(AppReleaseSymbols, HostingError);
public readonly union SourceMapParseResult(SourceMapReader, SymbolParseFailure);
public readonly union WasmSymbolParseResult(WasmSymbolTable, SymbolParseFailure);

public sealed record LoadedAppSymbol(
    AppSymbolKind Kind,
    string Target,
    SourceMapReader? SourceMap = null,
    WasmSymbolTable? Wasm = null);

public static class AppSymbolHints
{
    public const string MissingWasmSymbols =
        "No Wasm symbols uploaded for this release. Build with debug line tables (Rust: debug = \"line-tables-only\", TinyGo: default debug, Go: omit -s) and redeploy with ts app deploy.";

    public const string MissingGuestSourceMap =
        "No guest source map uploaded for this release. Redeploy with ts app deploy so index.js.map is uploaded.";

    public static string MissingBrowserSourceMap(string target) =>
        $"No source map uploaded for browser bundle '{target}'. Build with external source maps and redeploy with ts app deploy.";

    public const string HostileOrInvalidSymbol =
        "The uploaded symbol file could not be parsed within safety limits.";
}

internal static class SymbolPathRules
{
    public static string CleanSourcePath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var path = source.Replace('\\', '/');
        if (path.StartsWith("webpack://", StringComparison.OrdinalIgnoreCase))
        {
            path = path[10..];
        }
        else if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = path[7..];
        }
        else if (path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                path = uri.AbsolutePath;
            }
        }

        var query = path.IndexOfAny(['?', '#']);
        if (query >= 0)
        {
            path = path[..query];
        }

        var parts = new List<string>();
        foreach (var raw in path.Split('/'))
        {
            if (raw.Length == 0 || raw == "." || raw == "..")
            {
                continue;
            }

            parts.Add(raw);
        }

        return string.Join('/', parts);
    }

    public static bool IsValidTarget(string? target)
    {
        if (target is not { Length: > 0 and <= AppSymbolLimits.MaxTargetLength })
        {
            return false;
        }

        if (target[0] == '/' || target[^1] == '/')
        {
            return false;
        }

        for (var i = 0; i < target.Length; i++)
        {
            var c = target[i];
            if (c < 0x20 || c == 0x7f || c is '\\' or '?' or '#' or '%' or ':')
            {
                return false;
            }
        }

        var span = target.AsSpan();
        foreach (var range in span.Split('/'))
        {
            var segment = span[range];
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsInApp(string? file, string? function)
    {
        if (!string.IsNullOrEmpty(file))
        {
            if (file.Contains("node_modules/", StringComparison.Ordinal)
                || file.StartsWith("terrascale:", StringComparison.Ordinal)
                || file.StartsWith("rustc/", StringComparison.Ordinal)
                || file.Contains("/.rustup/", StringComparison.Ordinal)
                || file.Contains("/.cargo/registry/", StringComparison.Ordinal)
                || file.Contains("tinygo/src/", StringComparison.Ordinal)
                || file.Contains("/src/runtime/", StringComparison.Ordinal)
                || file.Contains("usr/local/go/src/", StringComparison.Ordinal)
                || file.Contains("usr/lib/go/src/", StringComparison.Ordinal)
                || file.Contains("usr/lib/go-", StringComparison.Ordinal)
                || file == "index.js" && function == "<anonymous>"
                || file.StartsWith("library/std/", StringComparison.Ordinal)
                || file.StartsWith("library/core/", StringComparison.Ordinal)
                || file.StartsWith("library/alloc/", StringComparison.Ordinal)
                || file.Contains("sdk/guest-", StringComparison.Ordinal)
                || file.Contains("@terrascale/", StringComparison.OrdinalIgnoreCase)
                || file.Contains("terrascale-app-", StringComparison.Ordinal)
                || file.EndsWith("/quickjs.c", StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!string.IsNullOrEmpty(function))
        {
            if (function.StartsWith("terrascale_app::", StringComparison.Ordinal)
                || function.StartsWith("terrascale_guest_engine::", StringComparison.Ordinal)
                || function.StartsWith("rquickjs", StringComparison.Ordinal)
                || function.StartsWith("JS_", StringComparison.Ordinal)
                || function.Contains("github.com/TerraScale/terrascale/sdk/guest-go", StringComparison.Ordinal)
                || function.Contains("github.com_TerraScale_terrascale_sdk_guest_go", StringComparison.Ordinal)
                || function.StartsWith("_ZN14terrascale_app", StringComparison.Ordinal)
                || function.StartsWith("_ZN3std", StringComparison.Ordinal)
                || function.StartsWith("_ZN4core", StringComparison.Ordinal)
                || function.StartsWith("_ZN5alloc", StringComparison.Ordinal)
                || function.StartsWith("_RNv", StringComparison.Ordinal) && function.Contains("___rustc", StringComparison.Ordinal)
                || function.StartsWith("wasm-function[", StringComparison.Ordinal)
                || function.StartsWith("wasm_pc_f_loop", StringComparison.Ordinal)
                || function.StartsWith("unicode.", StringComparison.Ordinal)
                || function == "<goroutine wrapper>"
                || function.StartsWith("runtime.", StringComparison.Ordinal)
                || function.StartsWith("runtime/", StringComparison.Ordinal)
                || function.StartsWith("std::", StringComparison.Ordinal)
                || function.StartsWith("core::", StringComparison.Ordinal)
                || function.StartsWith("alloc::", StringComparison.Ordinal)
                || function.StartsWith("__rust", StringComparison.Ordinal)
                || function is "abort" or "tinygo_launch"
                || function.EndsWith(".command_export", StringComparison.Ordinal)
                || function.EndsWith("#wasmexport", StringComparison.Ordinal)
                || function.EndsWith("$gowrapper-wasmexport", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeLine(string line)
    {
        var trimmed = line.EndsWith('\r') ? line[..^1] : line;
        return trimmed.Length <= AppSymbolLimits.MaxSourceContextLineChars
            ? trimmed
            : trimmed[..AppSymbolLimits.MaxSourceContextLineChars];
    }

    public static string TruncateRaw(string raw) =>
        raw.Length <= AppSymbolLimits.MaxRawFrameLength
            ? raw
            : raw[..AppSymbolLimits.MaxRawFrameLength];
}
