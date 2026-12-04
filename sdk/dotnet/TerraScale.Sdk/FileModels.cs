using System.Net.Http.Headers;

namespace TerraScale.Sdk;

public sealed record DownloadOptions
{
    public string? IfNoneMatch { get; init; }

    public RangeHeaderValue? Range { get; init; }

    public bool Inline { get; init; }

    public static RangeHeaderValue ByteRange(long? from, long? to) => new(from, to);
}

public sealed record UploadOptions
{
    public string ContentType { get; init; } = "application/octet-stream";

    public bool CreateOnly { get; init; }
}

public sealed record ObjectHead(
    string Key,
    string? ETag,
    DateTimeOffset? LastModified,
    long? ContentLength,
    string? ContentType,
    string? Sha256,
    string? ContentDisposition,
    bool NotModified);

public static class ObjectHeaders
{
    public const string Sha256 = "X-TerraScale-Sha256";

    public const string IfNoneMatch = "If-None-Match";

    public const string Range = "Range";

    public const string AnyETag = "*";

    public const string InlineDisposition = "inline";
}
