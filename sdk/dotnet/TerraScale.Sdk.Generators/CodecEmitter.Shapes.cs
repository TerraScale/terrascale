using System.Globalization;
using System.Text;

namespace TerraScale.Sdk.Generators;

internal sealed partial class CodecEmitter
{
    private const string Helpers = """
                internal static void Next(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    if (!reader.Read())
                    {
                        throw new global::System.Text.Json.JsonException("Unexpected end of JSON input.");
                    }
                }

                internal static global::System.Text.Json.JsonException Unexpected(global::System.Text.Json.JsonTokenType token, string target) =>
                    new("Unexpected JSON token '" + token.ToString() + "' while reading '" + target + "'.");

                internal static global::System.Text.Json.JsonException MissingRequired(string property, string target) =>
                    new("Required JSON property '" + property + "' is missing for '" + target + "'.");

                private static int CopyText(ref global::System.Text.Json.Utf8JsonReader reader, scoped global::System.Span<char> buffer)
                {
                    if (reader.TokenType != global::System.Text.Json.JsonTokenType.String)
                    {
                        throw Unexpected(reader.TokenType, "string");
                    }

                    var length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
                    if (length > buffer.Length)
                    {
                        throw new global::System.Text.Json.JsonException("JSON string value is too long.");
                    }

                    return reader.CopyString(buffer);
                }

                internal static char ReadChar(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    global::System.Span<char> buffer = stackalloc char[16];
                    if (CopyText(ref reader, buffer) != 1)
                    {
                        throw new global::System.Text.Json.JsonException("Expected a single character string.");
                    }

                    return buffer[0];
                }

                internal static void WriteChar(global::System.Text.Json.Utf8JsonWriter writer, char value)
                {
                    global::System.Span<char> buffer = stackalloc char[1];
                    buffer[0] = value;
                    writer.WriteStringValue(buffer);
                }

                internal static global::System.DateTimeOffset ReadDateTimeOffset(ref global::System.Text.Json.Utf8JsonReader reader) =>
        #if NETWASM
                    global::TerraScale.Sdk.TerraScaleJsonTime.ReadDateTimeOffset(ref reader);
        #else
                    reader.GetDateTimeOffset();
        #endif

                internal static global::System.DateTime ReadDateTime(ref global::System.Text.Json.Utf8JsonReader reader) =>
        #if NETWASM
                    global::TerraScale.Sdk.TerraScaleJsonTime.ReadDateTime(ref reader);
        #else
                    reader.GetDateTime();
        #endif

                internal static void WriteDateTime(global::System.Text.Json.Utf8JsonWriter writer, global::System.DateTime value) =>
        #if NETWASM
                    global::TerraScale.Sdk.TerraScaleJsonTime.WriteDateTime(writer, value);
        #else
                    writer.WriteStringValue(value);
        #endif

                internal static void WriteDateTimeOffset(global::System.Text.Json.Utf8JsonWriter writer, global::System.DateTimeOffset value) =>
        #if NETWASM
                    global::TerraScale.Sdk.TerraScaleJsonTime.WriteDateTimeOffset(writer, value);
        #else
                    writer.WriteStringValue(value);
        #endif

                internal static global::System.DateOnly ReadDateOnly(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    global::System.Span<char> buffer = stackalloc char[64];
                    var length = CopyText(ref reader, buffer);
                    if (!global::System.DateOnly.TryParseExact(buffer.Slice(0, length), "yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.None, out var value))
                    {
                        throw new global::System.Text.Json.JsonException("Invalid DateOnly value.");
                    }

                    return value;
                }

                internal static void WriteDateOnly(global::System.Text.Json.Utf8JsonWriter writer, global::System.DateOnly value)
                {
                    global::System.Span<char> buffer = stackalloc char[16];
                    value.TryFormat(buffer, out var written, "yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture);
                    writer.WriteStringValue(buffer.Slice(0, written));
                }

                internal static global::System.TimeOnly ReadTimeOnly(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    global::System.Span<char> buffer = stackalloc char[64];
                    var length = CopyText(ref reader, buffer);
                    if (!global::System.TimeOnly.TryParse(buffer.Slice(0, length), global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.None, out var value))
                    {
                        throw new global::System.Text.Json.JsonException("Invalid TimeOnly value.");
                    }

                    return value;
                }

                internal static void WriteTimeOnly(global::System.Text.Json.Utf8JsonWriter writer, global::System.TimeOnly value) =>
                    WriteTimeSpan(writer, value.ToTimeSpan());

                internal static global::System.TimeSpan ReadTimeSpan(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    global::System.Span<char> buffer = stackalloc char[64];
                    var length = CopyText(ref reader, buffer);
                    if (!global::System.TimeSpan.TryParseExact(buffer.Slice(0, length), "c", global::System.Globalization.CultureInfo.InvariantCulture, out var value))
                    {
                        throw new global::System.Text.Json.JsonException("Invalid TimeSpan value.");
                    }

                    return value;
                }

                internal static void WriteTimeSpan(global::System.Text.Json.Utf8JsonWriter writer, global::System.TimeSpan value)
                {
                    global::System.Span<char> buffer = stackalloc char[32];
                    value.TryFormat(buffer, out var written, "c", global::System.Globalization.CultureInfo.InvariantCulture);
                    writer.WriteStringValue(buffer.Slice(0, written));
                }

                internal static global::System.Uri? ReadUri(ref global::System.Text.Json.Utf8JsonReader reader)
                {
                    if (reader.TokenType == global::System.Text.Json.JsonTokenType.Null)
                    {
                        return null;
                    }

                    if (reader.TokenType != global::System.Text.Json.JsonTokenType.String)
                    {
                        throw Unexpected(reader.TokenType, "Uri");
                    }

                    return new global::System.Uri(reader.GetString()!, global::System.UriKind.RelativeOrAbsolute);
                }

                internal static void WriteUri(global::System.Text.Json.Utf8JsonWriter writer, global::System.Uri? value)
                {
                    if (value is null)
                    {
                        writer.WriteNullValue();
                        return;
                    }

                    writer.WriteStringValue(value.OriginalString);
                }

                internal static byte[]? ReadBytes(ref global::System.Text.Json.Utf8JsonReader reader) =>
                    reader.TokenType == global::System.Text.Json.JsonTokenType.Null ? null : reader.GetBytesFromBase64();

                internal static void WriteBytes(global::System.Text.Json.Utf8JsonWriter writer, byte[]? value)
                {
                    if (value is null)
                    {
                        writer.WriteNullValue();
                        return;
                    }

                    writer.WriteBase64StringValue(value);
                }

                internal static void WriteElement(global::System.Text.Json.Utf8JsonWriter writer, global::System.Text.Json.JsonElement value)
                {
                    if (value.ValueKind == global::System.Text.Json.JsonValueKind.Undefined)
                    {
                        writer.WriteNullValue();
                        return;
                    }

                    value.WriteTo(writer);
                }

                internal static global::System.Text.Json.Nodes.JsonObject? ReadJsonObject(ref global::System.Text.Json.Utf8JsonReader reader) =>
                    global::System.Text.Json.Nodes.JsonNode.Parse(ref reader) switch
                    {
                        null => null,
                        global::System.Text.Json.Nodes.JsonObject value => value,
                        _ => throw new global::System.Text.Json.JsonException("Expected a JSON object."),
                    };

                internal static global::System.Text.Json.Nodes.JsonArray? ReadJsonArray(ref global::System.Text.Json.Utf8JsonReader reader) =>
                    global::System.Text.Json.Nodes.JsonNode.Parse(ref reader) switch
                    {
                        null => null,
                        global::System.Text.Json.Nodes.JsonArray value => value,
                        _ => throw new global::System.Text.Json.JsonException("Expected a JSON array."),
                    };

                internal static void WriteNode(global::System.Text.Json.Utf8JsonWriter writer, global::System.Text.Json.Nodes.JsonNode? value)
                {
                    if (value is null)
                    {
                        writer.WriteNullValue();
                        return;
                    }

                    value.WriteTo(writer);
                }
        """;

    private void EmitShapes(StringBuilder source)
    {
        source.Append("    ").Append(GeneratedCode).Append('\n')
            .Append("    internal static class ").Append(Shapes).Append('\n')
            .Append("    {\n")
            .Append(Helpers)
            .Append('\n')
            .Append(shapeMembers)
            .Append("    }\n\n");
    }

    private string ReadExpression(TypeShape shape) => shape.Kind switch
    {
        ShapeKind.String => "reader.GetString()",
        ShapeKind.Boolean => "reader.GetBoolean()",
        ShapeKind.Byte => "reader.GetByte()",
        ShapeKind.SByte => "reader.GetSByte()",
        ShapeKind.Int16 => "reader.GetInt16()",
        ShapeKind.UInt16 => "reader.GetUInt16()",
        ShapeKind.Int32 => "reader.GetInt32()",
        ShapeKind.UInt32 => "reader.GetUInt32()",
        ShapeKind.Int64 => "reader.GetInt64()",
        ShapeKind.UInt64 => "reader.GetUInt64()",
        ShapeKind.Single => "reader.GetSingle()",
        ShapeKind.Double => "reader.GetDouble()",
        ShapeKind.Decimal => "reader.GetDecimal()",
        ShapeKind.DateTime => Shapes + ".ReadDateTime(ref reader)",
        ShapeKind.DateTimeOffset => Shapes + ".ReadDateTimeOffset(ref reader)",
        ShapeKind.Guid => "reader.GetGuid()",
        ShapeKind.Char => Shapes + ".ReadChar(ref reader)",
        ShapeKind.DateOnly => Shapes + ".ReadDateOnly(ref reader)",
        ShapeKind.TimeOnly => Shapes + ".ReadTimeOnly(ref reader)",
        ShapeKind.TimeSpan => Shapes + ".ReadTimeSpan(ref reader)",
        ShapeKind.Uri => Shapes + ".ReadUri(ref reader)",
        ShapeKind.Bytes => Shapes + ".ReadBytes(ref reader)",
        ShapeKind.JsonElement => "global::System.Text.Json.JsonElement.ParseValue(ref reader)",
        ShapeKind.JsonNode => "global::System.Text.Json.Nodes.JsonNode.Parse(ref reader)",
        ShapeKind.JsonObject => Shapes + ".ReadJsonObject(ref reader)",
        ShapeKind.JsonArray => Shapes + ".ReadJsonArray(ref reader)",
        ShapeKind.Object => codecNames[shape.ObjectKey!] + ".Instance.Read(ref reader)",
        _ => Shapes + ".R" + ShapeId(shape).ToString(CultureInfo.InvariantCulture) + "(ref reader)",
    };

    private string WriteStatement(TypeShape shape, string value) => shape.Kind switch
    {
        ShapeKind.String => "writer.WriteStringValue(" + value + ");",
        ShapeKind.Boolean => "writer.WriteBooleanValue(" + value + ");",
        ShapeKind.Byte or ShapeKind.SByte or ShapeKind.Int16 or ShapeKind.UInt16 => "writer.WriteNumberValue((int)" + value + ");",
        ShapeKind.Int32 or ShapeKind.UInt32 or ShapeKind.Int64 or ShapeKind.UInt64 or ShapeKind.Single or ShapeKind.Double or ShapeKind.Decimal =>
            "writer.WriteNumberValue(" + value + ");",
        ShapeKind.Guid => "writer.WriteStringValue(" + value + ");",
        ShapeKind.DateTime => Shapes + ".WriteDateTime(writer, " + value + ");",
        ShapeKind.DateTimeOffset => Shapes + ".WriteDateTimeOffset(writer, " + value + ");",
        ShapeKind.Char => Shapes + ".WriteChar(writer, " + value + ");",
        ShapeKind.DateOnly => Shapes + ".WriteDateOnly(writer, " + value + ");",
        ShapeKind.TimeOnly => Shapes + ".WriteTimeOnly(writer, " + value + ");",
        ShapeKind.TimeSpan => Shapes + ".WriteTimeSpan(writer, " + value + ");",
        ShapeKind.Uri => Shapes + ".WriteUri(writer, " + value + ");",
        ShapeKind.Bytes => Shapes + ".WriteBytes(writer, " + value + ");",
        ShapeKind.JsonElement => Shapes + ".WriteElement(writer, " + value + ");",
        ShapeKind.JsonNode or ShapeKind.JsonObject or ShapeKind.JsonArray => Shapes + ".WriteNode(writer, " + value + ");",
        ShapeKind.Object => codecNames[shape.ObjectKey!] + ".Instance.Write(writer, " + value + "!);",
        _ => Shapes + ".W" + ShapeId(shape).ToString(CultureInfo.InvariantCulture) + "(writer, " + value + ");",
    };

    private int ShapeId(TypeShape shape)
    {
        var key = shape.Key;
        if (shapeIds.TryGetValue(key, out var id))
        {
            return id;
        }

        id = shapeIds.Count;
        shapeIds[key] = id;
        var method = new StringBuilder();
        switch (shape.Kind)
        {
            case ShapeKind.Nullable:
                EmitNullable(method, shape, id);
                break;
            case ShapeKind.Enum:
                EmitEnum(method, shape, id);
                break;
            case ShapeKind.Dictionary:
                EmitDictionary(method, shape, id);
                break;
            default:
                EmitCollection(method, shape, id);
                break;
        }

        shapeMembers.Append(method);
        return id;
    }

    private static StringBuilder ReadSignature(StringBuilder method, TypeShape shape, int id) =>
        method.Append("\n        internal static ").Append(shape.TypeName).Append(" R").Append(id)
            .Append("(ref ").Append(ReaderType).Append(" reader)\n")
            .Append("        {\n");

    private static StringBuilder WriteSignature(StringBuilder method, TypeShape shape, int id) =>
        method.Append("\n        internal static void W").Append(id)
            .Append('(').Append(WriterType).Append(" writer, ").Append(shape.TypeName).Append(" value)\n")
            .Append("        {\n");

    private static StringBuilder ExpectToken(StringBuilder method, string token, string target) =>
        method.Append("            if (reader.TokenType == ").Append(TokenType).Append(".Null)\n")
            .Append("            {\n")
            .Append("                return default!;\n")
            .Append("            }\n\n")
            .Append("            if (reader.TokenType != ").Append(TokenType).Append('.').Append(token).Append(")\n")
            .Append("            {\n")
            .Append("                throw Unexpected(reader.TokenType, ").Append(SymbolFacts.Literal(target)).Append(");\n")
            .Append("            }\n\n");

    private static StringBuilder WriteNullGuard(StringBuilder method, TypeShape shape) =>
        method.Append("            if (").Append(shape.IsValueType ? "value.IsDefault" : "value is null").Append(")\n")
            .Append("            {\n")
            .Append("                writer.WriteNullValue();\n")
            .Append("                return;\n")
            .Append("            }\n\n");

    private void EmitNullable(StringBuilder method, TypeShape shape, int id)
    {
        var element = shape.Element!;
        var read = ReadExpression(element);
        var write = WriteStatement(element, "item");
        ReadSignature(method, shape, id)
            .Append("            if (reader.TokenType == ").Append(TokenType).Append(".Null)\n")
            .Append("            {\n")
            .Append("                return null;\n")
            .Append("            }\n\n")
            .Append("            return (").Append(read).Append(")!;\n")
            .Append("        }\n");
        WriteSignature(method, shape, id)
            .Append("            if (value is { } item)\n")
            .Append("            {\n")
            .Append("                ").Append(write).Append('\n')
            .Append("            }\n")
            .Append("            else\n")
            .Append("            {\n")
            .Append("                writer.WriteNullValue();\n")
            .Append("            }\n")
            .Append("        }\n");
    }

    private void EmitCollection(StringBuilder method, TypeShape shape, int id)
    {
        var element = shape.Element!;
        var read = ReadExpression(element);
        var write = WriteStatement(element, "item");
        var (create, finish) = shape.Kind switch
        {
            ShapeKind.HashSet => ("new global::System.Collections.Generic.HashSet<" + element.TypeName + ">()", string.Empty),
            ShapeKind.ImmutableArray => ("global::System.Collections.Immutable.ImmutableArray.CreateBuilder<" + element.TypeName + ">()", ".ToImmutable()"),
            ShapeKind.Array => ("new global::System.Collections.Generic.List<" + element.TypeName + ">()", ".ToArray()"),
            _ => ("new global::System.Collections.Generic.List<" + element.TypeName + ">()", string.Empty),
        };

        ExpectToken(ReadSignature(method, shape, id), "StartArray", "array")
            .Append("            var items = ").Append(create).Append(";\n")
            .Append("            while (true)\n")
            .Append("            {\n")
            .Append("                Next(ref reader);\n")
            .Append("                if (reader.TokenType == ").Append(TokenType).Append(".EndArray)\n")
            .Append("                {\n")
            .Append("                    break;\n")
            .Append("                }\n\n")
            .Append("                items.Add((").Append(read).Append(")!);\n")
            .Append("            }\n\n")
            .Append("            return items").Append(finish).Append(";\n")
            .Append("        }\n");
        WriteNullGuard(WriteSignature(method, shape, id), shape)
            .Append("            writer.WriteStartArray();\n")
            .Append("            foreach (var item in value)\n")
            .Append("            {\n")
            .Append("                ").Append(write).Append('\n')
            .Append("            }\n\n")
            .Append("            writer.WriteEndArray();\n")
            .Append("        }\n");
    }

    private void EmitDictionary(StringBuilder method, TypeShape shape, int id)
    {
        var element = shape.Element!;
        var read = ReadExpression(element);
        var write = WriteStatement(element, "pair.Value");
        ExpectToken(ReadSignature(method, shape, id), "StartObject", "object")
            .Append("            var items = new global::System.Collections.Generic.Dictionary<string, ").Append(element.TypeName).Append(">();\n")
            .Append("            while (true)\n")
            .Append("            {\n")
            .Append("                Next(ref reader);\n")
            .Append("                if (reader.TokenType == ").Append(TokenType).Append(".EndObject)\n")
            .Append("                {\n")
            .Append("                    break;\n")
            .Append("                }\n\n")
            .Append("                var key = reader.GetString()!;\n")
            .Append("                Next(ref reader);\n")
            .Append("                items[key] = (").Append(read).Append(")!;\n")
            .Append("            }\n\n")
            .Append("            return items;\n")
            .Append("        }\n");
        WriteNullGuard(WriteSignature(method, shape, id), shape)
            .Append("            writer.WriteStartObject();\n")
            .Append("            foreach (var pair in value)\n")
            .Append("            {\n")
            .Append("                writer.WritePropertyName(pair.Key);\n")
            .Append("                ").Append(write).Append('\n')
            .Append("            }\n\n")
            .Append("            writer.WriteEndObject();\n")
            .Append("        }\n");
    }

    private static void EmitEnum(StringBuilder method, TypeShape shape, int id)
    {
        var info = shape.Enum!;
        var type = shape.TypeName;
        var numeric = info.IsUnsigned ? "GetUInt64" : "GetInt64";
        var cast = info.IsUnsigned ? "(ulong)" : "(long)";
        ReadSignature(method, shape, id)
            .Append("            if (reader.TokenType == ").Append(TokenType).Append(".Number)\n")
            .Append("            {\n")
            .Append("                return (").Append(type).Append(")reader.").Append(numeric).Append("();\n")
            .Append("            }\n\n")
            .Append("            if (reader.TokenType != ").Append(TokenType).Append(".String)\n")
            .Append("            {\n")
            .Append("                throw Unexpected(reader.TokenType, ").Append(SymbolFacts.Literal(type)).Append(");\n")
            .Append("            }\n\n");
        foreach (var member in info.Members)
        {
            method.Append("            if (reader.ValueTextEquals(").Append(SymbolFacts.Literal(member.JsonName)).Append("u8))\n")
                .Append("            {\n")
                .Append("                return ").Append(type).Append('.').Append(member.Name).Append(";\n")
                .Append("            }\n\n");
        }

        method.Append("            if (global::System.Enum.TryParse<").Append(type).Append(">(reader.GetString(), true, out var parsed))\n")
            .Append("            {\n")
            .Append("                return parsed;\n")
            .Append("            }\n\n")
            .Append("            throw new global::System.Text.Json.JsonException(\"Invalid value for enum '").Append(type).Append("'.\");\n")
            .Append("        }\n");

        WriteSignature(method, shape, id);
        if (info.AsString && info.Members.Count > 0)
        {
            var fields = new StringBuilder();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            method.Append("            switch (value)\n")
                .Append("            {\n");
            var index = 0;
            foreach (var member in info.Members)
            {
                if (!seen.Add(member.Value))
                {
                    continue;
                }

                var field = "E" + id.ToString(CultureInfo.InvariantCulture) + "_" + index.ToString(CultureInfo.InvariantCulture);
                fields.Append("\n        private static readonly ").Append(EncodedText).Append(' ').Append(field)
                    .Append(" = ").Append(EncodedText).Append(".Encode(").Append(SymbolFacts.Literal(member.JsonName)).Append(");\n");
                method.Append("                case ").Append(type).Append('.').Append(member.Name).Append(":\n")
                    .Append("                    writer.WriteStringValue(").Append(field).Append(");\n")
                    .Append("                    return;\n");
                index++;
            }

            method.Append("            }\n\n")
                .Append(info.IsFlags
                    ? "            writer.WriteStringValue(value.ToString());\n"
                    : "            writer.WriteNumberValue(" + cast + "value);\n")
                .Append("        }\n")
                .Append(fields);
            return;
        }

        method.Append(info.AsString && info.IsFlags
                ? "            writer.WriteStringValue(value.ToString());\n"
                : "            writer.WriteNumberValue(" + cast + "value);\n")
            .Append("        }\n");
    }
}
