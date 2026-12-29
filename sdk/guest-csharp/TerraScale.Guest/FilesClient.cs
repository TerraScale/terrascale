using System.Text;
using System.Text.Json;

namespace TerraScale.Guest;

public sealed record FileObject(
    string Key,
    long SizeBytes,
    string Sha256,
    string ContentType,
    string Etag,
    string UpdatedAt)
{
    internal static FileObject FromJson(JsonElement el) =>
        new(
            GuestJson.GetString(el, "key"),
            GuestJson.GetInt64(el, "sizeBytes"),
            GuestJson.GetString(el, "sha256"),
            GuestJson.GetString(el, "contentType"),
            GuestJson.GetString(el, "etag"),
            GuestJson.GetString(el, "updatedAt"));
}

public sealed record FileDownload(FileObject Object, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
}

public sealed record FileObjectPage(IReadOnlyList<FileObject> Items, string? NextCursor);

public readonly union FileObjectResult(FileObject, HostError);
public readonly union FileDownloadResult(FileDownload, HostError);
public readonly union OptionalFileObjectResult(FileObject, NotFound, HostError);
public readonly union FileListResult(FileObjectPage, HostError);

public sealed class FilesClient
{
    public BucketClient Bucket(string bindingName) => new(bindingName);

    public FileObjectResult Put(
        string bucket,
        string key,
        ReadOnlySpan<byte> body,
        string? contentType = null,
        bool ifNoneMatch = false)
    {
        return GuestAbi.Call(HostModule.Files, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "put");
            w.WriteString("bucket", bucket);
            w.WriteString("key", key);
            if (contentType is not null)
            {
                w.WriteString("contentType", contentType);
            }

            if (ifNoneMatch)
            {
                w.WriteBoolean("ifNoneMatch", true);
            }

            w.WriteEndObject();
        }, body) switch
        {
            HostRawOk ok => FileObject.FromJson(ok.Result),
            HostError err => err,
        };
    }

    public FileObjectResult PutText(
        string bucket,
        string key,
        string text,
        string contentType = "text/plain; charset=utf-8",
        bool ifNoneMatch = false) =>
        Put(bucket, key, Encoding.UTF8.GetBytes(text), contentType, ifNoneMatch);

    public FileDownloadResult Get(string bucket, string key, long? offset = null, long? length = null)
    {
        return GuestAbi.Call(HostModule.Files, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "get");
            w.WriteString("bucket", bucket);
            w.WriteString("key", key);
            if (offset is { } o)
            {
                w.WriteNumber("offset", o);
            }

            if (length is { } l)
            {
                w.WriteNumber("length", l);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new FileDownload(FileObject.FromJson(ok.Result), ok.Body.ToArray()),
            HostError err => err,
        };
    }

    public OptionalFileObjectResult Head(string bucket, string key)
    {
        return GuestAbi.Call(HostModule.Files, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "head");
            w.WriteString("bucket", bucket);
            w.WriteString("key", key);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ok.Result.ValueKind == JsonValueKind.Object
                ? FileObject.FromJson(ok.Result)
                : NotFound.Value,
            HostError err => err,
        };
    }

    public FileListResult List(string bucket, string? prefix = null, int? limit = null, string? cursor = null)
    {
        return GuestAbi.Call(HostModule.Files, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "list");
            w.WriteString("bucket", bucket);
            if (prefix is not null)
            {
                w.WriteString("prefix", prefix);
            }

            if (limit is { } l)
            {
                w.WriteNumber("limit", l);
            }

            if (cursor is not null)
            {
                w.WriteString("cursor", cursor);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParsePage(ok.Result),
            HostError err => err,
        };
    }

    public DeleteResult Delete(string bucket, string key)
    {
        return GuestAbi.Call(HostModule.Files, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "delete");
            w.WriteString("bucket", bucket);
            w.WriteString("key", key);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new DeletedFlag(GuestJson.GetBool(ok.Result, "deleted")),
            HostError err => err,
        };
    }

    private static FileObjectPage ParsePage(JsonElement el)
    {
        var items = new List<FileObject>();
        if (el.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    items.Add(FileObject.FromJson(item));
                }
            }
        }

        return new FileObjectPage(items, GuestJson.GetOptionalString(el, "nextCursor"));
    }
}

public sealed class BucketClient(string bucket)
{
    private readonly FilesClient files = new();

    public FileObjectResult Put(string key, ReadOnlySpan<byte> body, string? contentType = null, bool ifNoneMatch = false) =>
        files.Put(bucket, key, body, contentType, ifNoneMatch);

    public FileObjectResult PutText(string key, string text, string contentType = "text/plain; charset=utf-8", bool ifNoneMatch = false) =>
        files.PutText(bucket, key, text, contentType, ifNoneMatch);

    public FileDownloadResult Get(string key, long? offset = null, long? length = null) =>
        files.Get(bucket, key, offset, length);

    public OptionalFileObjectResult Head(string key) =>
        files.Head(bucket, key);

    public FileListResult List(string? prefix = null, int? limit = null, string? cursor = null) =>
        files.List(bucket, prefix, limit, cursor);

    public DeleteResult Delete(string key) =>
        files.Delete(bucket, key);
}
