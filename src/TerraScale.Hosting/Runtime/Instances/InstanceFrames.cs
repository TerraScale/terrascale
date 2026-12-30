using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace TerraScale.Hosting;

public static partial class AppInstanceFrames
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    private static readonly byte[][] JsonStopFrames = BuildAllStopFrames(AbiFormat.Json);
    private static readonly byte[][] MsgPackStopFrames = BuildAllStopFrames(AbiFormat.MessagePack);

    public static byte[] BuildStartFrame(
        AbiFormat wire,
        string instanceId,
        string? key,
        AppTenant? tenant,
        string version)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("instance"u8);
            writer.WriteStartObject();
            writer.WriteString("id"u8, instanceId);
            if (!string.IsNullOrEmpty(key))
            {
                writer.WriteString("key"u8, key);
            }

            writer.WriteEndObject();

            if (tenant is null)
            {
                writer.WriteNull("tenant"u8);
            }
            else
            {
                writer.WritePropertyName("tenant"u8);
                writer.WriteStartObject();
                writer.WriteString("id"u8, tenant.Id);
                writer.WriteString("externalId"u8, tenant.ExternalId);
                if (!string.IsNullOrEmpty(tenant.Slug))
                {
                    writer.WriteString("slug"u8, tenant.Slug);
                }

                writer.WriteEndObject();
            }

            writer.WriteString("version"u8, version);
            writer.WriteEndObject();
        }

        if (wire == AbiFormat.Json)
        {
            return WrapJsonMeta(buffer.WrittenSpan);
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return AbiFrame.Write(wire, doc.RootElement);
    }

    public static byte[] BuildStopFrame(AbiFormat wire, AppInstanceStopReason reason)
    {
        var idx = (int)reason;
        if ((uint)idx >= (uint)JsonStopFrames.Length)
        {
            idx = (int)AppInstanceStopReason.Evicted;
        }

        return wire == AbiFormat.MessagePack ? MsgPackStopFrames[idx] : JsonStopFrames[idx];
    }

    public static byte[] InjectInstance(ReadOnlySpan<byte> requestFrame, AppInstanceMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (requestFrame.Length < AbiFrame.HeaderSize)
        {
            return requestFrame.ToArray();
        }

        var format = (AbiFormat)requestFrame[0];
        if (format == AbiFormat.Json)
        {
            return InjectJsonFrame(requestFrame, metadata);
        }

        if (format == AbiFormat.MessagePack)
        {
            return InjectMessagePackFrame(requestFrame, metadata);
        }

        return requestFrame.ToArray();
    }

    private static byte[] InjectJsonFrame(ReadOnlySpan<byte> frame, AppInstanceMetadata metadata)
    {
        var rawMetaLength = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(4, 4));
        if (rawMetaLength == 0 || rawMetaLength > AppPlatformLimits.MaxMetaBytes)
        {
            return frame.ToArray();
        }

        var metaLength = (int)rawMetaLength;
        if (metaLength > frame.Length - AbiFrame.HeaderSize)
        {
            return frame.ToArray();
        }

        var metaSpan = frame.Slice(AbiFrame.HeaderSize, metaLength);
        var closeBraceIndex = metaLength - 1;
        while (closeBraceIndex >= 0 && IsJsonWhitespace(metaSpan[closeBraceIndex]))
        {
            closeBraceIndex--;
        }

        if (closeBraceIndex < 1 || metaSpan[closeBraceIndex] != (byte)'}')
        {
            return frame.ToArray();
        }

        var prevIndex = closeBraceIndex - 1;
        while (prevIndex >= 0 && IsJsonWhitespace(metaSpan[prevIndex]))
        {
            prevIndex--;
        }

        var needsComma = prevIndex >= 0 && metaSpan[prevIndex] != (byte)'{';

        var snippetBuffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(snippetBuffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("instance"u8);
            WriteInstanceObject(writer, metadata);
            writer.WriteEndObject();
        }

        var fullSnippet = snippetBuffer.WrittenSpan;
        var innerSnippet = fullSnippet.Slice(1, fullSnippet.Length - 2);
        var extraBytes = innerSnippet.Length + (needsComma ? 1 : 0);
        var newMetaLength = closeBraceIndex + extraBytes + 1;
        if (newMetaLength > AppPlatformLimits.MaxMetaBytes)
        {
            return frame.ToArray();
        }

        var bodySpan = frame.Slice(AbiFrame.HeaderSize + metaLength);
        var result = new byte[AbiFrame.HeaderSize + newMetaLength + bodySpan.Length];
        result[0] = (byte)AbiFormat.Json;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)newMetaLength);

        var dest = result.AsSpan(AbiFrame.HeaderSize);
        metaSpan.Slice(0, closeBraceIndex).CopyTo(dest);
        var pos = closeBraceIndex;
        if (needsComma)
        {
            dest[pos++] = (byte)',';
        }

        innerSnippet.CopyTo(dest.Slice(pos));
        pos += innerSnippet.Length;
        dest[pos] = (byte)'}';

        if (!bodySpan.IsEmpty)
        {
            bodySpan.CopyTo(result.AsSpan(AbiFrame.HeaderSize + newMetaLength));
        }

        return result;
    }

    private static byte[] InjectMessagePackFrame(ReadOnlySpan<byte> frame, AppInstanceMetadata metadata)
    {
        var copy = frame.ToArray();
        var read = AbiFrame.Read(copy);
        switch (read)
        {
            case AbiMalformed:
                return copy;
            case AbiMessage msg:
                var jsonBuffer = new ArrayBufferWriter<byte>(256);
                using (var writer = new Utf8JsonWriter(jsonBuffer, WriterOptions))
                {
                    writer.WriteStartObject();
                    foreach (var prop in msg.Meta.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, "instance", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        prop.WriteTo(writer);
                    }

                    writer.WritePropertyName("instance"u8);
                    WriteInstanceObject(writer, metadata);
                    writer.WriteEndObject();
                }

                using (var merged = JsonDocument.Parse(jsonBuffer.WrittenMemory))
                {
                    return AbiFrame.Write(AbiFormat.MessagePack, merged.RootElement, msg.Body);
                }
        }
        throw new System.Diagnostics.UnreachableException();
    }

    private static void WriteInstanceObject(Utf8JsonWriter writer, AppInstanceMetadata metadata)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, metadata.Id);
        writer.WriteNumber("calls"u8, metadata.Calls);
        writer.WriteString("startedAt"u8, metadata.StartedAt);
        if (!string.IsNullOrEmpty(metadata.Key))
        {
            writer.WriteString("key"u8, metadata.Key);
        }

        writer.WriteEndObject();
    }

    private static byte[] WrapJsonMeta(ReadOnlySpan<byte> metaJson)
    {
        var output = new byte[AbiFrame.HeaderSize + metaJson.Length];
        output[0] = (byte)AbiFormat.Json;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)metaJson.Length);
        metaJson.CopyTo(output.AsSpan(AbiFrame.HeaderSize));
        return output;
    }

    private static bool IsJsonWhitespace(byte b) =>
        b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static byte[][] BuildAllStopFrames(AbiFormat wire)
    {
        var values = Enum.GetValues<AppInstanceStopReason>();
        var frames = new byte[values.Length][];
        for (var i = 0; i < values.Length; i++)
        {
            var reasonText = AppInstanceReasonFormatting.ToWire(values[i]);
            var buffer = new ArrayBufferWriter<byte>(32);
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString("reason"u8, reasonText);
                writer.WriteEndObject();
            }

            if (wire == AbiFormat.Json)
            {
                frames[i] = WrapJsonMeta(buffer.WrittenSpan);
            }
            else
            {
                using var doc = JsonDocument.Parse(buffer.WrittenMemory);
                frames[i] = AbiFrame.Write(wire, doc.RootElement);
            }
        }

        return frames;
    }
}
