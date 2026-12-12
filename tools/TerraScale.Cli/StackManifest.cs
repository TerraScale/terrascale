using System.Text;
using TerraScale.Hosting;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using Table = System.Collections.Generic.IDictionary<string, object>;
using YamlScalar = YamlDotNet.Core.Events.Scalar;

namespace TerraScale.Cli;

internal sealed record StackBuild(string Context, string Dockerfile);

internal sealed record LoadedStack(StackSpec Spec, StackBuild? Build);

internal readonly union StackManifestResult(LoadedStack, HostingError);

internal static partial class StackManifest
{
    private const int MaxBytes = 128 * 1024;
    private const int MaxDepth = 12;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TomlSerializerOptions TomlOptions = new() { MaxDepth = MaxDepth };
    private static readonly object YamlNull = new();

    public static async ValueTask<StackManifestResult> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is not (".toml" or ".yml" or ".yaml"))
            {
                return Invalid("Use terrascale.toml or a Compose .yaml or .yml file.");
            }

            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var bytes = new byte[MaxBytes + 1];
            var size = await file.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
            if (size is 0 or > MaxBytes)
            {
                return Invalid("Stack manifests must be between 1 byte and 128 KiB.");
            }

            var start = bytes.AsSpan(0, size).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            var text = Utf8.GetString(bytes, start, size - start);
            ct.ThrowIfCancellationRequested();
            if (extension == ".toml")
            {
                var syntax = SyntaxParser.Parse(text, TomlOptions, validate: true);
                if (syntax.HasErrors)
                {
                    return Invalid($"Invalid TOML or duplicate key on line {syntax.Diagnostics[0].Span.Start.Line + 1}.");
                }

                var table = TomlSerializer.Deserialize<TomlTable>(text, TomlOptions);
                return table is null ? Invalid("Expected a TOML stack manifest.") : new Reader(false).Read(table, "");
            }

            using var reader = new StringReader(text);
            var parser = new Parser(reader);
            if (!parser.TryConsume<StreamStart>(out _) || !parser.TryConsume<DocumentStart>(out _)
                || ReadYaml(parser, 0) is not Table root || !parser.TryConsume<DocumentEnd>(out _)
                || !parser.TryConsume<StreamEnd>(out _))
            {
                return Invalid("Use one Compose mapping with unique keys, no anchors, aliases, tags or nested documents.");
            }

            return new Reader(true).Read(root, new FileInfo(path).Directory?.Name.ToLowerInvariant() ?? "");
        }
        catch (TomlException error)
        {
            return Invalid($"Invalid TOML near line {error.Line}.");
        }
        catch (YamlException error)
        {
            return Invalid($"Invalid Compose YAML near line {error.Start.Line}.");
        }
        catch (DecoderFallbackException)
        {
            return Invalid("Save the stack manifest as UTF-8.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Invalid("Could not read the stack manifest. Check its path and permissions.");
        }
    }

    private static object? ReadYaml(IParser parser, int depth)
    {
        if (depth > MaxDepth || parser.Current is not NodeEvent { Anchor.IsEmpty: true, Tag.IsEmpty: true })
        {
            return null;
        }

        if (parser.TryConsume<YamlScalar>(out var scalar))
        {
            return scalar.Style == ScalarStyle.Plain && scalar.Value is "" or "~" or "null" or "Null" or "NULL"
                ? YamlNull : scalar.Value;
        }

        if (parser.TryConsume<SequenceStart>(out _))
        {
            List<object> array = [];
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                if (ReadYaml(parser, depth + 1) is not { } value)
                {
                    return null;
                }
                array.Add(value);
            }
            return array;
        }

        if (parser.TryConsume<MappingStart>(out _))
        {
            Dictionary<string, object> map = new(StringComparer.Ordinal);
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                if (parser.Current is not YamlScalar { Anchor.IsEmpty: true, Tag.IsEmpty: true }
                    || !parser.TryConsume<YamlScalar>(out var key) || key.Value is "" or "<<"
                    || ReadYaml(parser, depth + 1) is not { } value || !map.TryAdd(key.Value, value))
                {
                    return null;
                }
            }
            return map;
        }
        return null;
    }

    private static HostingError Invalid(string message) => new(400, "invalid_stack_manifest", message);
}
