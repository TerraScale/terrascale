using System.Text.Json;

namespace TerraScale.Apps;

public sealed class Upload
{
    internal Upload(JsonElement item)
    {
        Id = item.GetProperty("id").GetString()!;
        Name = item.GetProperty("name").GetString()!;
        Bytes = item.GetProperty("bytes").GetInt64();
    }

    public string Id { get; }
    public string Name { get; }
    public long Bytes { get; }
}

public sealed partial class Response
{
    internal string? Filename { get; private init; }
    internal Action<Utf8JsonWriter>? Storage { get; private set; }

    public static Response Download(string filename, string text) =>
        new() { Body = text, Format = "text", Filename = filename };

    public static Response ListUploads(string folder) =>
        new() { Read = writer => writer.WriteString("listUploads", folder) };

    public static Response FindUpload(string folder, string owner, string id) => new()
    {
        Read = writer =>
        {
            writer.WriteString("listUploads", folder);
            Attachment(writer, folder, owner, id, false);
        }
    };

    public static Response SendUpload(string folder, string owner, string id, bool play = false) => new()
    {
        Body = "",
        Format = "text",
        Storage = writer => Attachment(writer, folder, owner, id, play)
    };

    private static void Attachment(Utf8JsonWriter writer, string folder, string owner, string id, bool play)
    {
        writer.WriteStartObject("attachment");
        writer.WriteString("folder", folder);
        writer.WriteString("owner", owner);
        writer.WriteString("id", id);
        if (play)
        {
            writer.WriteBoolean("play", true);
        }
        writer.WriteEndObject();
    }

    public Response SaveText(string folder, string filename, string contents)
    {
        Storage = writer =>
        {
            writer.WriteStartObject("saveFile");
            writer.WriteString("folder", folder);
            writer.WriteString("name", filename);
            writer.WriteString("contents", contents);
            writer.WriteEndObject();
        };
        return this;
    }
}
