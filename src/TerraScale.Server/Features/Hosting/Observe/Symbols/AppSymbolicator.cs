using System.Diagnostics;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed class AppSymbolicator(AppSymbolStore store, IAppBlobs blobs)
{
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, CachedSymbol> _cache = new(StringComparer.Ordinal);
    private long _clock;

    private sealed class CachedSymbol(LoadedAppSymbol symbol, long lastUsed)
    {
        public LoadedAppSymbol Symbol { get; } = symbol;
        public long LastUsed { get; set; } = lastUsed;
    }

    public async ValueTask<SymbolicationResponse> SymbolicateAsync(
        AppKey key,
        string releaseVersion,
        string? rawStack,
        IReadOnlyList<RawStackFrame>? frames,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(rawStack) && (frames is null || frames.Count == 0))
        {
            return new SymbolicationResponse([], HasSymbols: false, Truncated: false);
        }

        var loaded = new List<LoadedAppSymbol>();
        var recordResult = await store.GetAsync(key, releaseVersion, cancellationToken).ConfigureAwait(false);
        if (recordResult is AppReleaseSymbols record)
        {
            for (var i = 0; i < record.Symbols.Count; i++)
            {
                var entry = record.Symbols[i];
                var parsed = await LoadCachedAsync(key, entry, cancellationToken).ConfigureAwait(false);
                if (parsed is not null)
                {
                    loaded.Add(parsed);
                }
            }
        }

        return Symbolicate(loaded, rawStack, frames);
    }

    public SymbolicationResponse Symbolicate(
        IReadOnlyList<LoadedAppSymbol> symbols,
        string? rawStack,
        IReadOnlyList<RawStackFrame>? frames)
    {
        var started = Stopwatch.GetTimestamp();
        List<RawStackFrame> input;
        var truncated = false;
        if (frames is { Count: > 0 })
        {
            input = new List<RawStackFrame>(Math.Min(frames.Count, AppSymbolLimits.MaxInputFrames));
            for (var i = 0; i < frames.Count && i < AppSymbolLimits.MaxInputFrames; i++)
            {
                input.Add(frames[i]);
            }

            truncated = frames.Count > AppSymbolLimits.MaxInputFrames;
        }
        else
        {
            (input, truncated) = StackFrameParser.Parse(rawStack);
        }

        if (input.Count == 0)
        {
            return new SymbolicationResponse([], symbols.Count > 0, truncated);
        }

        WasmSymbolTable? wasm = null;
        SourceMapReader? guestMap = null;
        var browserMaps = new List<(string Target, SourceMapReader Map)>();
        for (var i = 0; i < symbols.Count; i++)
        {
            var sym = symbols[i];
            switch (sym.Kind)
            {
                case AppSymbolKind.Wasm when sym.Wasm is not null:
                    wasm ??= sym.Wasm;
                    break;
                case AppSymbolKind.GuestSourceMap when sym.SourceMap is not null:
                    guestMap ??= sym.SourceMap;
                    break;
                case AppSymbolKind.BrowserSourceMap when sym.SourceMap is not null:
                    browserMaps.Add((SymbolPathRules.CleanSourcePath(sym.Target), sym.SourceMap));
                    break;
            }
        }

        var output = new List<SymbolicatedFrame>(input.Count);
        string? topHint = null;

        for (var i = 0; i < input.Count; i++)
        {
            if (output.Count >= AppSymbolLimits.MaxOutputFrames
                || Stopwatch.GetElapsedTime(started) > AppSymbolLimits.MaxSymbolicationTime)
            {
                truncated = true;
                break;
            }

            var rawFrame = input[i];
            var resolved = ResolveFrame(rawFrame, wasm, guestMap, browserMaps);
            for (var r = 0; r < resolved.Count; r++)
            {
                if (output.Count >= AppSymbolLimits.MaxOutputFrames)
                {
                    truncated = true;
                    break;
                }

                var frame = resolved[r];
                topHint ??= frame.Hint;
                output.Add(frame);
            }
        }

        return new SymbolicationResponse(output, symbols.Count > 0, truncated, topHint);
    }

    private static List<SymbolicatedFrame> ResolveFrame(
        RawStackFrame frame,
        WasmSymbolTable? wasm,
        SourceMapReader? guestMap,
        List<(string Target, SourceMapReader Map)> browserMaps)
    {
        if (frame.Source == AppSymbolSource.Wasm || frame.WasmOffset is not null || frame.WasmFunctionIndex is not null)
        {
            var wasmFrames = wasm?.Resolve(frame.WasmOffset, frame.WasmFunctionIndex, frame.Function);
            if (wasmFrames is null || wasmFrames.Count == 0)
            {
                var function = frame.Function ?? (frame.WasmFunctionIndex is { } index ? $"wasm-function[{index}]" : null);
                return
                [
                    new SymbolicatedFrame(
                        function,
                        frame.File,
                        frame.Line,
                        frame.Column,
                        InApp: function is not null && SymbolPathRules.IsInApp(frame.File, function),
                        Inlined: false,
                        Symbolicated: false,
                        frame.Raw,
                        Hint: AppSymbolHints.MissingWasmSymbols),
                ];
            }

            var expanded = new List<SymbolicatedFrame>(wasmFrames.Count);
            for (var i = 0; i < wasmFrames.Count; i++)
            {
                var wf = wasmFrames[i];
                expanded.Add(new SymbolicatedFrame(
                    wf.Function,
                    wf.File,
                    wf.Line,
                    wf.Column,
                    InApp: SymbolPathRules.IsInApp(wf.File, wf.Function),
                    Inlined: wf.Inlined,
                    Symbolicated: wf.File is not null || wf.Function is not null,
                    frame.Raw));
            }

            return expanded;
        }

        if (frame.Source == AppSymbolSource.GuestJs)
        {
            if (guestMap is null || frame.Line is null || frame.Column is null)
            {
                return
                [
                    new SymbolicatedFrame(
                        frame.Function,
                        frame.File,
                        frame.Line,
                        frame.Column,
                        InApp: SymbolPathRules.IsInApp(frame.File, frame.Function),
                        Inlined: false,
                        Symbolicated: false,
                        frame.Raw,
                        Hint: guestMap is null ? AppSymbolHints.MissingGuestSourceMap : null),
                ];
            }

            var mapped = guestMap.Map(frame.Line.Value, frame.Column.Value);
            if (mapped is null)
            {
                var inApp = SymbolPathRules.IsInApp(frame.File, frame.Function);
                return
                [
                    new SymbolicatedFrame(
                        frame.Function,
                        frame.File,
                        frame.Line,
                        frame.Column,
                        InApp: inApp,
                        Inlined: false,
                        Symbolicated: false,
                        frame.Raw,
                        Hint: inApp ? AppSymbolHints.MissingGuestSourceMap : null),
                ];
            }

            return
            [
                new SymbolicatedFrame(
                    mapped.Name ?? frame.Function,
                    mapped.File,
                    mapped.Line,
                    mapped.Column,
                    InApp: SymbolPathRules.IsInApp(mapped.File, mapped.Name ?? frame.Function),
                    Inlined: false,
                    Symbolicated: true,
                    frame.Raw,
                    Context: mapped.Context),
            ];
        }

        if (frame.Source == AppSymbolSource.BrowserJs)
        {
            var fileTarget = SymbolPathRules.CleanSourcePath(frame.File);
            var map = FindBrowserMap(browserMaps, fileTarget);
            if (map is null || frame.Line is null || frame.Column is null)
            {
                return
                [
                    new SymbolicatedFrame(
                        frame.Function,
                        frame.File,
                        frame.Line,
                        frame.Column,
                        InApp: SymbolPathRules.IsInApp(frame.File, frame.Function),
                        Inlined: false,
                        Symbolicated: false,
                        frame.Raw,
                        Hint: map is null && !string.IsNullOrEmpty(fileTarget) ? AppSymbolHints.MissingBrowserSourceMap(fileTarget) : null),
                ];
            }

            var mapped = map.Map(frame.Line.Value, frame.Column.Value);
            if (mapped is null)
            {
                return
                [
                    new SymbolicatedFrame(
                        frame.Function,
                        frame.File,
                        frame.Line,
                        frame.Column,
                        InApp: SymbolPathRules.IsInApp(frame.File, frame.Function),
                        Inlined: false,
                        Symbolicated: false,
                        frame.Raw,
                        Hint: AppSymbolHints.MissingBrowserSourceMap(fileTarget)),
                ];
            }

            return
            [
                new SymbolicatedFrame(
                    mapped.Name ?? frame.Function,
                    mapped.File,
                    mapped.Line,
                    mapped.Column,
                    InApp: SymbolPathRules.IsInApp(mapped.File, mapped.Name ?? frame.Function),
                    Inlined: false,
                    Symbolicated: true,
                    frame.Raw,
                    Context: mapped.Context),
            ];
        }

        return
        [
            new SymbolicatedFrame(
                frame.Function,
                frame.File,
                frame.Line,
                frame.Column,
                InApp: SymbolPathRules.IsInApp(frame.File, frame.Function),
                Inlined: false,
                Symbolicated: frame.File is not null && frame.Line is not null,
                frame.Raw),
        ];
    }

    private static SourceMapReader? FindBrowserMap(List<(string Target, SourceMapReader Map)> maps, string fileTarget)
    {
        if (maps.Count == 0 || string.IsNullOrEmpty(fileTarget))
        {
            return null;
        }

        for (var i = 0; i < maps.Count; i++)
        {
            if (string.Equals(maps[i].Target, fileTarget, StringComparison.Ordinal))
            {
                return maps[i].Map;
            }
        }

        for (var i = 0; i < maps.Count; i++)
        {
            if (fileTarget.EndsWith("/" + maps[i].Target, StringComparison.Ordinal)
                || maps[i].Target.EndsWith("/" + fileTarget, StringComparison.Ordinal))
            {
                return maps[i].Map;
            }
        }

        var slash = fileTarget.LastIndexOf('/');
        var fileName = slash >= 0 ? fileTarget[(slash + 1)..] : fileTarget;
        for (var i = 0; i < maps.Count; i++)
        {
            var t = maps[i].Target;
            var tSlash = t.LastIndexOf('/');
            var tName = tSlash >= 0 ? t[(tSlash + 1)..] : t;
            if (string.Equals(tName, fileName, StringComparison.Ordinal))
            {
                return maps[i].Map;
            }
        }

        return null;
    }

    private async ValueTask<LoadedAppSymbol?> LoadCachedAsync(AppKey key, AppSymbolEntry entry, CancellationToken cancellationToken)
    {
        var cacheKey = $"{entry.Kind}:{entry.Target}:{entry.Sha256}";
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(cacheKey, out var hit))
            {
                hit.LastUsed = ++_clock;
                return hit.Symbol;
            }
        }

        var opened = await blobs.OpenAsync(key, entry.Sha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is HostingError)
        {
            return null;
        }

        await using var content = opened switch
        {
            AppBlobContent blob => blob,
            HostingError => throw new InvalidOperationException(),
        };

        if (content.Bytes <= 0 || content.Bytes > AppSymbolLimits.MaxSymbolFileBytes)
        {
            return null;
        }

        var buffer = new byte[content.Bytes];
        var read = await content.Content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read != buffer.Length)
        {
            return null;
        }

        LoadedAppSymbol? loaded = entry.Kind switch
        {
            AppSymbolKind.Wasm => WasmSymbolTable.Parse(buffer) switch
            {
                WasmSymbolTable table => new LoadedAppSymbol(entry.Kind, entry.Target, Wasm: table),
                SymbolParseFailure => null,
            },
            AppSymbolKind.GuestSourceMap or AppSymbolKind.BrowserSourceMap => SourceMapReader.Parse(buffer) switch
            {
                SourceMapReader reader => new LoadedAppSymbol(entry.Kind, entry.Target, SourceMap: reader),
                SymbolParseFailure => null,
            },
            _ => null,
        };

        if (loaded is null)
        {
            return null;
        }

        lock (_cacheGate)
        {
            if (_cache.Count >= AppSymbolLimits.MaxCacheEntries && !_cache.ContainsKey(cacheKey))
            {
                string? oldestKey = null;
                var oldestTick = long.MaxValue;
                foreach (var (k, v) in _cache)
                {
                    if (v.LastUsed < oldestTick)
                    {
                        oldestTick = v.LastUsed;
                        oldestKey = k;
                    }
                }

                if (oldestKey is not null)
                {
                    _cache.Remove(oldestKey);
                }
            }

            _cache[cacheKey] = new CachedSymbol(loaded, ++_clock);
        }

        return loaded;
    }
}
