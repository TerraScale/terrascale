using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Symbols;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal readonly record struct ErrorSymbolicationResult(
    IReadOnlyList<ErrorStackFrame> Frames,
    bool HasSymbols,
    bool AnySymbolicated,
    string? Hint);

internal sealed partial class AppErrorSymbolicationService(
    TimeProvider timeProvider,
    AppSymbolicator? symbolicator = null,
    AppSymbolStore? symbolStore = null)
{
    public const int MaxCacheEntries = 512;
    public const int MaxEntriesPerRelease = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<CacheKey, CacheEntry> _cache = new();
    private readonly Dictionary<ReleaseKey, int> _perReleaseCounts = new();
    private long _clock;

    public bool IsEnabled => symbolicator is not null;

    public async ValueTask<AppErrorEventDetail> SymbolicateEventAsync(
        AppKey key,
        AppErrorEventDetail ev,
        CancellationToken cancellationToken)
    {
        if (symbolicator is null || string.IsNullOrWhiteSpace(ev.Stack))
        {
            return ev;
        }

        var source = ErrorLabels.ParseSource(ev.Source);
        var resolved = await SymbolicateStackAsync(
            key,
            ev.Release,
            ev.Stack,
            ev.Frames,
            source,
            cancellationToken).ConfigureAwait(false);

        return ev with
        {
            Frames = resolved.Frames,
            HasSymbols = resolved.HasSymbols,
            SymbolicationHint = resolved.Hint,
        };
    }

    public async ValueTask<ErrorSymbolicationResult> SymbolicateStackAsync(
        AppKey key,
        string release,
        string? rawStack,
        IReadOnlyList<ErrorStackFrame> fallbackFrames,
        ErrorSource source,
        CancellationToken cancellationToken)
    {
        if (symbolicator is null || string.IsNullOrWhiteSpace(rawStack))
        {
            return new ErrorSymbolicationResult(fallbackFrames, HasSymbols: false, AnySymbolicated: false, Hint: null);
        }

        var cleanRelease = string.IsNullOrWhiteSpace(release) ? "unknown" : release.Trim();
        DateTimeOffset? symbolsStamp = null;
        if (symbolStore is not null)
        {
            var meta = await symbolStore.GetAsync(key, cleanRelease, cancellationToken).ConfigureAwait(false);
            if (meta is AppReleaseSymbols record && record.Symbols.Count > 0)
            {
                symbolsStamp = record.CreatedAt;
            }
        }

        var stackHash = HashStack(rawStack, source);
        var cacheKey = new CacheKey(key.ProjectId, key.Name, cleanRelease, stackHash);
        if (symbolsStamp is { } stamp && TryGetCached(cacheKey, stamp, out var cached))
        {
            return cached;
        }

        SymbolicationResponse response;
        try
        {
            response = await symbolicator.SymbolicateAsync(key, cleanRelease, rawStack, frames: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ErrorSymbolicationResult(fallbackFrames, HasSymbols: false, AnySymbolicated: false, Hint: null);
        }

        var converted = ConvertResponse(response, fallbackFrames, source);
        if (converted.HasSymbols)
        {
            var effectiveStamp = symbolsStamp ?? timeProvider.GetUtcNow();
            PutCached(cacheKey, new ReleaseKey(key.ProjectId, key.Name, cleanRelease), effectiveStamp, converted);
        }

        return converted;
    }

    public void InvalidateRelease(AppKey key, string release)
    {
        var rel = new ReleaseKey(key.ProjectId, key.Name, release);
        lock (_gate)
        {
            if (!_perReleaseCounts.ContainsKey(rel))
            {
                return;
            }

            var toRemove = new List<CacheKey>();
            foreach (var k in _cache.Keys)
            {
                if (k.ProjectId == rel.ProjectId && k.App == rel.App && k.Release == rel.Release)
                {
                    toRemove.Add(k);
                }
            }

            for (var i = 0; i < toRemove.Count; i++)
            {
                _cache.Remove(toRemove[i]);
            }

            _perReleaseCounts.Remove(rel);
        }
    }

    private bool TryGetCached(CacheKey key, DateTimeOffset symbolsStamp, out ErrorSymbolicationResult result)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var entry) && entry.SymbolsCreatedAt == symbolsStamp)
            {
                entry.LastUsed = ++_clock;
                result = entry.Result;
                return true;
            }
        }

        result = default;
        return false;
    }

    private void PutCached(CacheKey key, ReleaseKey releaseKey, DateTimeOffset symbolsStamp, ErrorSymbolicationResult result)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var existing))
            {
                existing.SymbolsCreatedAt = symbolsStamp;
                existing.Result = result;
                existing.LastUsed = ++_clock;
                return;
            }

            var relCount = _perReleaseCounts.GetValueOrDefault(releaseKey);
            if (relCount >= MaxEntriesPerRelease)
            {
                EvictOldestInRelease(releaseKey);
            }

            if (_cache.Count >= MaxCacheEntries)
            {
                EvictOldestGlobal();
            }

            _cache[key] = new CacheEntry(releaseKey, symbolsStamp, result, ++_clock);
            _perReleaseCounts[releaseKey] = _perReleaseCounts.GetValueOrDefault(releaseKey) + 1;
        }
    }

    private void EvictOldestInRelease(ReleaseKey releaseKey)
    {
        CacheKey? victim = null;
        var oldest = long.MaxValue;
        foreach (var (k, v) in _cache)
        {
            if (v.Release == releaseKey && v.LastUsed < oldest)
            {
                oldest = v.LastUsed;
                victim = k;
            }
        }

        if (victim is { } target && _cache.Remove(target))
        {
            DecrementReleaseCount(releaseKey);
        }
    }

    private void EvictOldestGlobal()
    {
        CacheKey? victim = null;
        ReleaseKey victimRelease = default;
        var oldest = long.MaxValue;
        foreach (var (k, v) in _cache)
        {
            if (v.LastUsed < oldest)
            {
                oldest = v.LastUsed;
                victim = k;
                victimRelease = v.Release;
            }
        }

        if (victim is { } target && _cache.Remove(target))
        {
            DecrementReleaseCount(victimRelease);
        }
    }

    private void DecrementReleaseCount(ReleaseKey releaseKey)
    {
        if (_perReleaseCounts.TryGetValue(releaseKey, out var count))
        {
            if (count <= 1)
            {
                _perReleaseCounts.Remove(releaseKey);
            }
            else
            {
                _perReleaseCounts[releaseKey] = count - 1;
            }
        }
    }

    private static ErrorSymbolicationResult ConvertResponse(
        SymbolicationResponse response,
        IReadOnlyList<ErrorStackFrame> fallbackFrames,
        ErrorSource source)
    {
        if (response.Frames.Count == 0)
        {
            if (fallbackFrames.Count == 0)
            {
                return new ErrorSymbolicationResult([], response.HasSymbols, AnySymbolicated: false, response.Hint);
            }

            var fallbackHint = response.Hint ?? InferMissingHint(fallbackFrames, source);
            if (fallbackHint is null)
            {
                return new ErrorSymbolicationResult(fallbackFrames, response.HasSymbols, AnySymbolicated: false, null);
            }

            var annotated = new ErrorStackFrame[fallbackFrames.Count];
            for (var i = 0; i < fallbackFrames.Count; i++)
            {
                var f = fallbackFrames[i];
                annotated[i] = f.Symbolicated || f.Hint is not null ? f : f with { Hint = fallbackHint };
            }

            return new ErrorSymbolicationResult(annotated, response.HasSymbols, AnySymbolicated: false, fallbackHint);
        }

        var frames = new ErrorStackFrame[response.Frames.Count];
        var anySymbolicated = false;
        string? topHint = response.Hint;

        for (var i = 0; i < response.Frames.Count; i++)
        {
            var sf = response.Frames[i];
            if (sf.Symbolicated)
            {
                anySymbolicated = true;
            }

            topHint ??= sf.Hint;
            var file = string.IsNullOrWhiteSpace(sf.File)
                ? "<unknown>"
                : ErrorScrubber.SanitizeLine(sf.File.Trim(), 256);
            var function = string.IsNullOrWhiteSpace(sf.Function)
                ? "<anonymous>"
                : ErrorScrubber.SanitizeLine(sf.Function.Trim(), 256);
            var raw = ErrorScrubber.SanitizeLine(sf.Raw, 512);
            var context = ConvertContext(sf.Context);
            var language = InferLanguage(file, raw, source);
            var address = ExtractAddress(sf.Raw);
            var inApp = sf.InApp && !IsRuntimeSymbol(file, function);

            frames[i] = new ErrorStackFrame(
                Function: function,
                File: file,
                Line: sf.Line,
                Column: sf.Column,
                InApp: inApp,
                Module: null,
                Language: language,
                Address: address,
                Raw: raw,
                Inlined: sf.Inlined,
                Symbolicated: sf.Symbolicated,
                Context: context,
                Hint: sf.Hint);
        }

        return new ErrorSymbolicationResult(frames, response.HasSymbols, anySymbolicated, topHint);
    }

    private static ErrorSourceContext? ConvertContext(SymbolSourceContext? ctx)
    {
        if (ctx is null || ctx.Lines.Count == 0)
        {
            return null;
        }

        var count = Math.Min(ctx.Lines.Count, AppSymbolLimits.MaxSourceContextLines);
        var lines = new string[count];
        for (var i = 0; i < count; i++)
        {
            lines[i] = ErrorScrubber.SanitizeLine(ctx.Lines[i], AppSymbolLimits.MaxSourceContextLineChars);
        }

        var highlight = Math.Clamp(ctx.HighlightIndex, 0, count - 1);
        return new ErrorSourceContext(ctx.StartLine, lines, highlight);
    }

    private static bool IsRuntimeSymbol(string file, string function)
    {
        if (function.StartsWith("runtime.", StringComparison.Ordinal)
            || function.StartsWith("(*runtime.", StringComparison.Ordinal)
            || function.StartsWith("(runtime.", StringComparison.Ordinal)
            || function.StartsWith("internal/", StringComparison.Ordinal)
            || function.StartsWith("(*internal/", StringComparison.Ordinal)
            || function.StartsWith("(internal/", StringComparison.Ordinal)
            || function.StartsWith("std::", StringComparison.Ordinal)
            || function.StartsWith("core::", StringComparison.Ordinal)
            || function.StartsWith("alloc::", StringComparison.Ordinal)
            || function.StartsWith("__rust_", StringComparison.Ordinal))
        {
            return true;
        }

        if (file.Contains("tinygo/src/", StringComparison.OrdinalIgnoreCase)
            || file.Contains("go/src/runtime/", StringComparison.OrdinalIgnoreCase)
            || file.Contains("go/src/internal/", StringComparison.OrdinalIgnoreCase)
            || file.Contains("/rustc/", StringComparison.OrdinalIgnoreCase)
            || file.Contains("/.cargo/registry/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (file == "<unknown>" && (function.Contains("reflectlite", StringComparison.Ordinal) || function.StartsWith("__", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private static string InferLanguage(string file, string raw, ErrorSource source)
    {
        if (file.EndsWith(".go", StringComparison.OrdinalIgnoreCase))
        {
            return "go";
        }

        if (file.EndsWith(".rs", StringComparison.OrdinalIgnoreCase))
        {
            return "rust";
        }

        if (file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase))
        {
            return source == ErrorSource.Browser ? "browser" : "js";
        }

        if (file.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("wasm", StringComparison.OrdinalIgnoreCase))
        {
            return "wasm";
        }

        return source == ErrorSource.Browser ? "browser" : "unknown";
    }

    private static string? InferMissingHint(IReadOnlyList<ErrorStackFrame> frames, ErrorSource source)
    {
        if (source == ErrorSource.Browser)
        {
            var target = frames[0].File;
            return string.IsNullOrEmpty(target) || target == "<unknown>"
                ? AppSymbolHints.MissingGuestSourceMap
                : AppSymbolHints.MissingBrowserSourceMap(target);
        }

        for (var i = 0; i < frames.Count; i++)
        {
            var lang = frames[i].Language;
            if (lang is "wasm" or "tinygo" or "rust" or "go")
            {
                return AppSymbolHints.MissingWasmSymbols;
            }

            if (lang == "js")
            {
                return AppSymbolHints.MissingGuestSourceMap;
            }
        }

        return null;
    }

    private static string? ExtractAddress(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var match = HexAddressRegex().Match(raw);
        return match.Success ? match.Value : null;
    }

    private static string HashStack(string rawStack, ErrorSource source)
    {
        var input = $"{(byte)source}\0{rawStack}";
        var bytes = Encoding.UTF8.GetBytes(input);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    [GeneratedRegex(@"0x[0-9a-fA-F]{2,16}", RegexOptions.CultureInvariant)]
    private static partial Regex HexAddressRegex();

    private readonly record struct CacheKey(string ProjectId, string App, string Release, string StackHash);

    private readonly record struct ReleaseKey(string ProjectId, string App, string Release);

    private sealed class CacheEntry(ReleaseKey release, DateTimeOffset symbolsCreatedAt, ErrorSymbolicationResult result, long lastUsed)
    {
        public ReleaseKey Release { get; } = release;
        public DateTimeOffset SymbolsCreatedAt { get; set; } = symbolsCreatedAt;
        public ErrorSymbolicationResult Result { get; set; } = result;
        public long LastUsed { get; set; } = lastUsed;
    }
}
