using System.Net.Http.Headers;

namespace TerraScale;

public sealed record DownloadOptions
{
    public string? IfNoneMatch { get; init; }

    public string? IfMatch { get; init; }

    public RangeHeaderValue? Range { get; init; }

    public bool Inline { get; init; }

    public static RangeHeaderValue ByteRange(long? from, long? to) => new(from, to);
}

public sealed record UploadOptions
{
    public string ContentType { get; init; } = "application/octet-stream";

    public bool CreateOnly { get; init; }

    public string? IfMatch { get; init; }
}

public sealed record UploadLinkOptions
{
    public TimeSpan? ExpiresIn { get; init; }

    public string? ContentType { get; init; }

    public long? MaxBytes { get; init; }

    public bool CreateOnly { get; init; }
}

public sealed record CopyObjectOptions
{
    public string? SourceBucket { get; init; }

    public string? IfMatch { get; init; }

    public bool CreateOnly { get; init; }

    public string? TargetIfMatch { get; init; }
}

public sealed record FileLink(string Url, string Method, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

internal sealed record CreateFileLinkRequest(string Method, string Key, int? ExpiresIn, string? ContentType = null, long? MaxBytes = null, bool? CreateOnly = null);

internal sealed record CopyObjectRequest(string SourceKey, string Key, string? SourceBucket, string? IfMatch, string? IfNoneMatch, string? TargetIfMatch);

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

    public const string IfMatch = "If-Match";

    public const string Range = "Range";

    public const string AnyETag = "*";

    public const string InlineDisposition = "inline";
}
