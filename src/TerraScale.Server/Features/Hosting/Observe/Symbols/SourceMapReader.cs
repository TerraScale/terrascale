using System.Diagnostics;
using System.Text.Json;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed record SourceMapLocation(
    string File,
    int Line,
    int Column,
    string? Name,
    SymbolSourceContext? Context);

public sealed class SourceMapReader
{
    private readonly record struct Segment(int GeneratedColumn, int Source, int Line, int Column, int Name);

    private readonly string[] _sources;
    private readonly string?[] _names;
    private readonly string?[] _sourcesContent;
    private readonly Segment[][] _lines;

    private SourceMapReader(string[] sources, string?[] names, string?[] sourcesContent, Segment[][] lines)
    {
        _sources = sources;
        _names = names;
        _sourcesContent = sourcesContent;
        _lines = lines;
    }

    public int SourceCount => _sources.Length;
    public int LineCount => _lines.Length;

    public static SourceMapParseResult Parse(ReadOnlyMemory<byte> utf8, TimeSpan? timeout = null)
    {
        if (utf8.Length == 0)
        {
            return new SymbolParseFailure("empty_map", "Source map is empty.");
        }

        if (utf8.Length > AppSymbolLimits.MaxSymbolFileBytes)
        {
            return new SymbolParseFailure("map_too_large", $"Source map exceeds {AppSymbolLimits.MaxSymbolFileBytes} bytes.");
        }

        var budget = timeout ?? AppSymbolLimits.MaxSourceMapParseTime;
        var started = Stopwatch.GetTimestamp();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = AppSymbolLimits.MaxSourceMapDepth });
        }
        catch (JsonException)
        {
            return new SymbolParseFailure("invalid_json", "Source map is not valid JSON.");
        }
        catch (ArgumentException)
        {
            return new SymbolParseFailure("invalid_json", "Source map JSON exceeds maximum nesting depth.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new SymbolParseFailure("invalid_map", "Source map root must be a JSON object.");
            }

            if (root.TryGetProperty("version", out var versionEl)
                && (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out var version) || version != 3))
            {
                return new SymbolParseFailure("unsupported_version", "Only source map version 3 is supported.");
            }

            if (Stopwatch.GetElapsedTime(started) > budget)
            {
                return new SymbolParseFailure("parse_timeout", "Source map parsing timed out.");
            }

            if (!root.TryGetProperty("mappings", out var mappingsEl) || mappingsEl.ValueKind != JsonValueKind.String)
            {
                return new SymbolParseFailure("missing_mappings", "Source map is missing string 'mappings'.");
            }

            var sourceRoot = root.TryGetProperty("sourceRoot", out var rootEl) && rootEl.ValueKind == JsonValueKind.String
                ? rootEl.GetString() ?? string.Empty
                : string.Empty;

            if (!TryReadStrings(root, "sources", AppSymbolLimits.MaxSourceMapSources, started, budget, out var rawSources, out var srcError))
            {
                return srcError!;
            }

            var sources = new string[rawSources.Length];
            for (var i = 0; i < rawSources.Length; i++)
            {
                sources[i] = SymbolPathRules.CleanSourcePath(sourceRoot + (rawSources[i] ?? string.Empty));
            }

            if (!TryReadStrings(root, "names", AppSymbolLimits.MaxSourceMapNames, started, budget, out var names, out var namesError))
            {
                return namesError!;
            }

            string?[] sourcesContent = [];
            if (root.TryGetProperty("sourcesContent", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
            {
                var contentCount = contentEl.GetArrayLength();
                if (contentCount > AppSymbolLimits.MaxSourceMapSources)
                {
                    return new SymbolParseFailure("too_many_sources", "Source map contains too many sourcesContent entries.");
                }

                sourcesContent = new string?[contentCount];
                var idx = 0;
                foreach (var item in contentEl.EnumerateArray())
                {
                    if ((idx & 63) == 0 && Stopwatch.GetElapsedTime(started) > budget)
                    {
                        return new SymbolParseFailure("parse_timeout", "Source map parsing timed out.");
                    }

                    sourcesContent[idx++] = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                }
            }

            var mappings = mappingsEl.GetString();
            if (string.IsNullOrEmpty(mappings))
            {
                return new SourceMapReader(sources, names, sourcesContent, []);
            }

            return DecodeMappings(mappings, sources, names, sourcesContent, started, budget);
        }
    }

    public SourceMapLocation? Map(int oneBasedLine, int oneBasedColumn)
    {
        var lineIndex = oneBasedLine - 1;
        if (lineIndex < 0 || lineIndex >= _lines.Length)
        {
            return null;
        }

        var segments = _lines[lineIndex];
        if (segments.Length == 0)
        {
            return null;
        }

        var targetCol = Math.Max(0, oneBasedColumn - 1);
        var low = 0;
        var high = segments.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            if (segments[mid].GeneratedColumn <= targetCol)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0)
        {
            return null;
        }

        var seg = segments[found];
        if (seg.Source < 0 || seg.Source >= _sources.Length)
        {
            return null;
        }

        var file = _sources[seg.Source];
        if (string.IsNullOrEmpty(file))
        {
            return null;
        }

        var name = seg.Name >= 0 && seg.Name < _names.Length ? _names[seg.Name] : null;
        var context = ExtractContext(seg.Source, seg.Line + 1);
        return new SourceMapLocation(file, seg.Line + 1, seg.Column + 1, name, context);
    }

    private SymbolSourceContext? ExtractContext(int sourceIndex, int oneBasedLine)
    {
        if (sourceIndex < 0 || sourceIndex >= _sourcesContent.Length)
        {
            return null;
        }

        var content = _sourcesContent[sourceIndex];
        if (string.IsNullOrEmpty(content) || oneBasedLine <= 0)
        {
            return null;
        }

        var startLine = Math.Max(1, oneBasedLine - 2);
        var endLine = oneBasedLine + 2;
        var lines = new List<string>(AppSymbolLimits.MaxSourceContextLines);
        var currentLine = 1;
        var lineStart = 0;
        for (var i = 0; i <= content.Length; i++)
        {
            if (i != content.Length && content[i] != '\n')
            {
                continue;
            }

            if (currentLine >= startLine && currentLine <= endLine)
            {
                var slice = content.Substring(lineStart, i - lineStart);
                lines.Add(SymbolPathRules.NormalizeLine(slice));
                if (currentLine == endLine)
                {
                    break;
                }
            }

            currentLine++;
            lineStart = i + 1;
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var highlight = oneBasedLine - startLine;
        if (highlight < 0 || highlight >= lines.Count)
        {
            return null;
        }

        return new SymbolSourceContext(startLine, lines, highlight);
    }

    private static bool TryReadStrings(
        JsonElement root,
        string property,
        int maxCount,
        long started,
        TimeSpan budget,
        out string?[] values,
        out SymbolParseFailure? error)
    {
        values = [];
        error = null;
        if (!root.TryGetProperty(property, out var arrayEl) || arrayEl.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        var count = arrayEl.GetArrayLength();
        if (count > maxCount)
        {
            error = new SymbolParseFailure("too_many_entries", $"Source map '{property}' exceeds {maxCount} entries.");
            return false;
        }

        var outValues = new string?[count];
        var idx = 0;
        foreach (var item in arrayEl.EnumerateArray())
        {
            if ((idx & 1023) == 0 && Stopwatch.GetElapsedTime(started) > budget)
            {
                error = new SymbolParseFailure("parse_timeout", "Source map parsing timed out.");
                return false;
            }

            outValues[idx++] = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        }

        values = outValues;
        return true;
    }

    private static SourceMapParseResult DecodeMappings(
        string mappings,
        string[] sources,
        string?[] names,
        string?[] sourcesContent,
        long started,
        TimeSpan budget)
    {
        var result = new List<Segment[]>();
        var current = new List<Segment>();
        var totalSegments = 0;
        int src = 0, line = 0, col = 0, name = 0;
        var pos = 0;
        var genCol = 0;
        Span<int> fields = stackalloc int[5];

        while (pos <= mappings.Length)
        {
            if ((totalSegments & 4095) == 0 && Stopwatch.GetElapsedTime(started) > budget)
            {
                return new SymbolParseFailure("parse_timeout", "Source map decoding timed out.");
            }

            if (pos == mappings.Length || mappings[pos] == ';')
            {
                if (result.Count >= AppSymbolLimits.MaxSourceMapLines)
                {
                    return new SymbolParseFailure("too_many_lines", $"Source map exceeds {AppSymbolLimits.MaxSourceMapLines} lines.");
                }

                if (current.Count > 1 && !IsSorted(current))
                {
                    current.Sort(static (a, b) => a.GeneratedColumn.CompareTo(b.GeneratedColumn));
                }

                result.Add(current.Count == 0 ? [] : current.ToArray());
                current.Clear();
                genCol = 0;
                pos++;
                continue;
            }

            if (mappings[pos] == ',')
            {
                pos++;
                continue;
            }

            if (++totalSegments > AppSymbolLimits.MaxSourceMapSegments)
            {
                return new SymbolParseFailure("too_many_segments", $"Source map exceeds {AppSymbolLimits.MaxSourceMapSegments} segments.");
            }

            var count = 0;
            while (pos < mappings.Length && mappings[pos] is not (',' or ';'))
            {
                if (count >= 5)
                {
                    return new SymbolParseFailure("invalid_mapping", "Source map segment has too many VLQ fields.");
                }

                if (!ReadVlq(mappings, ref pos, out fields[count]))
                {
                    return new SymbolParseFailure("invalid_mapping", "Source map contains an invalid VLQ sequence.");
                }

                count++;
            }

            if (count == 0)
            {
                continue;
            }

            genCol += fields[0];
            if (count >= 4)
            {
                src += fields[1];
                line += fields[2];
                col += fields[3];
                if (count == 5)
                {
                    name += fields[4];
                    current.Add(new Segment(genCol, src, line, col, name));
                }
                else
                {
                    current.Add(new Segment(genCol, src, line, col, -1));
                }
            }
            else
            {
                current.Add(new Segment(genCol, -1, 0, 0, -1));
            }
        }

        return new SourceMapReader(sources, names, sourcesContent, result.ToArray());
    }

    private static bool IsSorted(List<Segment> list)
    {
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i].GeneratedColumn < list[i - 1].GeneratedColumn)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ReadVlq(string text, ref int position, out int value)
    {
        var result = 0L;
        var shift = 0;
        while (position < text.Length)
        {
            var digit = text[position++] switch
            {
                >= 'A' and <= 'Z' and var c => c - 'A',
                >= 'a' and <= 'z' and var c => c - 'a' + 26,
                >= '0' and <= '9' and var c => c - '0' + 52,
                '+' => 62,
                '/' => 63,
                _ => -1,
            };

            if (digit < 0 || shift > 30)
            {
                value = 0;
                return false;
            }

            result |= (long)(digit & 31) << shift;
            shift += 5;
            if ((digit & 32) == 0)
            {
                var mag = result >> 1;
                if (mag > int.MaxValue)
                {
                    value = 0;
                    return false;
                }

                value = (result & 1) == 1 ? -(int)mag : (int)mag;
                return true;
            }
        }

        value = 0;
        return false;
    }
}
