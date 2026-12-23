using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.JavaScript;

internal readonly record struct MappedPosition(string File, int Line, int Column, string? Name);

internal sealed class SourceMap
{
    private readonly string[] sources;
    private readonly string?[] names;
    private readonly Segment[][] lines;

    private readonly record struct Segment(int GeneratedColumn, int Source, int Line, int Column, int Name);

    private SourceMap(string[] sources, string?[] names, Segment[][] lines)
    {
        this.sources = sources;
        this.names = names;
        this.lines = lines;
    }

    public static SourceMap? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (!root.TryGetProperty("mappings", out var mappings) || mappings.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var sourceRoot = root.TryGetProperty("sourceRoot", out var rootElement) && rootElement.ValueKind == JsonValueKind.String
                ? rootElement.GetString() ?? ""
                : "";
            var sources = Strings(root, "sources").Select(source => Clean(sourceRoot + (source ?? ""))).ToArray();
            var names = Strings(root, "names");
            return new SourceMap(sources, names, Decode(mappings.GetString() ?? ""));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public MappedPosition? Map(int line, int column)
    {
        var index = line - 1;
        if (index < 0 || index >= lines.Length)
        {
            return null;
        }

        var segments = lines[index];
        var low = 0;
        var high = segments.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            if (segments[mid].GeneratedColumn <= column)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0 || segments[found].Source < 0 || segments[found].Source >= sources.Length)
        {
            return null;
        }

        var segment = segments[found];
        var name = segment.Name >= 0 && segment.Name < names.Length ? names[segment.Name] : null;
        return new MappedPosition(sources[segment.Source], segment.Line + 1, segment.Column + 1, name);
    }

    public static bool IsUserFile(string file) =>
        !file.Contains("node_modules/", StringComparison.Ordinal) && !file.StartsWith("terrascale:", StringComparison.Ordinal);

    private static string?[] Strings(JsonElement root, string property) =>
        root.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? [.. array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)]
            : [];

    private static string Clean(string source)
    {
        var path = source.Replace('\\', '/');
        foreach (var prefix in new[] { "webpack://", "file://" })
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                path = path[prefix.Length..];
            }
        }

        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            switch (part)
            {
                case "" or ".":
                    break;
                case "..":
                    break;
                default:
                    parts.Add(part);
                    break;
            }
        }

        return string.Join('/', parts);
    }

    private static Segment[][] Decode(string mappings)
    {
        var result = new List<Segment[]>();
        var current = new List<Segment>();
        int source = 0, line = 0, column = 0, name = 0;
        var position = 0;
        Span<int> fields = stackalloc int[5];
        while (position <= mappings.Length)
        {
            if (position == mappings.Length || mappings[position] == ';')
            {
                result.Add([.. current.OrderBy(segment => segment.GeneratedColumn)]);
                current.Clear();
                position++;
                continue;
            }

            if (mappings[position] == ',')
            {
                position++;
                continue;
            }

            var count = 0;
            while (position < mappings.Length && mappings[position] is not (',' or ';') && count < 5)
            {
                if (!ReadVlq(mappings, ref position, out fields[count]))
                {
                    return [.. result];
                }

                count++;
            }

            var generated = (current.Count == 0 ? 0 : current[^1].GeneratedColumn) + fields[0];
            if (count >= 4)
            {
                source += fields[1];
                line += fields[2];
                column += fields[3];
                if (count == 5)
                {
                    name += fields[4];
                }

                current.Add(new Segment(generated, source, line, column, count == 5 ? name : -1));
            }
            else
            {
                current.Add(new Segment(generated, -1, 0, 0, -1));
            }
        }

        return [.. result];
    }

    private static bool ReadVlq(string text, ref int position, out int value)
    {
        var result = 0;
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

            result += (digit & 31) << shift;
            shift += 5;
            if ((digit & 32) == 0)
            {
                value = (result & 1) == 1 ? -(result >> 1) : result >> 1;
                return true;
            }
        }

        value = 0;
        return false;
    }

    public static FunctionSourceLocation Locate(SourceMap? map, string file, int line, int column, string bundleFile)
    {
        if (map is not null && file == bundleFile && map.Map(line, column - 1) is { } mapped)
        {
            return new FunctionSourceLocation(mapped.File, mapped.Line, mapped.Column);
        }

        return new FunctionSourceLocation(file, line, column);
    }
}
