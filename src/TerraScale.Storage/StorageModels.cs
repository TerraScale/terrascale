using System.Globalization;

namespace TerraScale.Storage;

public readonly record struct ByteRange(long Start, long? End)
{
    public bool IsValid => Start >= 0 && (End is null || End.Value >= Start);

    public string ToHeaderValue() =>
        End is { } end
            ? string.Create(CultureInfo.InvariantCulture, $"bytes={Start}-{end}")
            : string.Create(CultureInfo.InvariantCulture, $"bytes={Start}-");
}

public readonly record struct ContentRangeInfo(long Start, long End, long TotalLength)
{
    public static bool TryParse(string? header, out ContentRangeInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        var span = header.AsSpan().Trim();
        if (!span.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        span = span[6..].Trim();
        var slash = span.IndexOf('/');
        if (slash <= 0 || slash >= span.Length - 1)
        {
            return false;
        }

        var rangeSpan = span[..slash];
        var totalSpan = span[(slash + 1)..];
        var dash = rangeSpan.IndexOf('-');
        if (dash <= 0 || dash >= rangeSpan.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(rangeSpan[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !long.TryParse(rangeSpan[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || !long.TryParse(totalSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            || start > end
            || end >= total)
        {
            return false;
        }

        info = new ContentRangeInfo(start, end, total);
        return true;
    }

    public static bool TryParseTotalLength(string? header, out long totalLength)
    {
        totalLength = 0;
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        var span = header.AsSpan().Trim();
        var slash = span.IndexOf('/');
        if (slash < 0 || slash >= span.Length - 1)
        {
            return false;
        }

        return long.TryParse(span[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out totalLength);
    }
}

public sealed record ObjectPutOptions(
    string ContentType = StorageStreams.DefaultContentType,
    long? ContentLength = null,
    long MaxBytes = long.MaxValue,
    string? ExpectedSha256 = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    bool ComputeCrc32C = false)
{
    public static ObjectPutOptions Default { get; } = new();
}

public sealed record ObjectGetOptions(
    ByteRange? Range = null,
    string? IfMatch = null,
    string? IfNoneMatch = null,
    long? MaxBytes = null,
    TimeSpan? IdleTimeout = null)
{
    public static ObjectGetOptions Default { get; } = new();
}

public sealed record ObjectListOptions(
    string Prefix = "",
    string? Delimiter = null,
    string? ContinuationToken = null,
    int MaxKeys = 1000)
{
    public static ObjectListOptions Default { get; } = new();
}

public readonly record struct ObjectPutResult(string Key, long SizeBytes, string ETag, string Sha256, uint? Crc32C = null);

public readonly record struct ObjectDownloaded(string Key, string FilePath, long SizeBytes, string ETag, string Sha256);

public readonly record struct ObjectBytes(string Key, byte[] Content, string ContentType, string ETag);

public sealed record ObjectHead(
    string Key,
    long SizeBytes,
    string ContentType,
    string ETag,
    DateTimeOffset? LastModified,
    IReadOnlyDictionary<string, string> Metadata,
    ContentRangeInfo? ContentRange = null);

public sealed class ObjectStreamReader(Stream content, ObjectHead head, IDisposable? owner) : IAsyncDisposable, IDisposable
{
    public Stream Content { get; } = content ?? throw new ArgumentNullException(nameof(content));

    public ObjectHead Head { get; } = head ?? throw new ArgumentNullException(nameof(head));

    public void Dispose()
    {
        Content.Dispose();
        owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        owner?.Dispose();
    }
}

public readonly record struct ObjectSummary(string Key, long SizeBytes, string ETag, DateTimeOffset? LastModified);

public sealed record ObjectListPage(
    IReadOnlyList<ObjectSummary> Objects,
    IReadOnlyList<string> CommonPrefixes,
    bool IsTruncated,
    string? NextContinuationToken);

public sealed record ObjectListResult(IReadOnlyList<ObjectSummary> Objects, bool IsTruncated);

public readonly record struct BatchDeleteFailure(string Key, string Code, string Message);

public sealed record BatchDeleteResult(int DeletedCount, IReadOnlyList<BatchDeleteFailure> Failures);

public readonly record struct ObjectCopied(string Key, string ETag);

public readonly record struct MultipartStarted(string Key, string UploadId);

public readonly record struct MultipartPartUploaded(int PartNumber, string ETag, long SizeBytes, uint? Crc32C = null);

public readonly record struct MultipartCompleted(string Key, string ETag);

public readonly record struct ObjectNotFound(string Key);

public readonly record struct ObjectNotModified(string Key, string ETag);

public readonly record struct ObjectPreconditionFailed(string Key);

public readonly record struct ObjectRangeNotSatisfiable(string Key, long TotalLength);

public readonly record struct ObjectDeleted(string Key);

public readonly record struct StorageError(int StatusCode, string Code, string Detail)
{
    public const string DisabledCode = "disabled";

    public const string InvalidKeyCode = "invalid_key";

    public const string InvalidMetadataCode = "invalid_metadata";

    public const string TooLargeCode = "too_large";

    public const string TimeoutCode = "timeout";

    public const string TransportCode = "transport";

    public const string IoCode = "io";

    public const string RedirectCode = "redirect";

    public const string MalformedResponseCode = "malformed_response";

    public const string ChecksumMismatchCode = "checksum_mismatch";

    public static StorageError Disabled() => new(0, DisabledCode, "Object storage is disabled.");

    public static StorageError InvalidKey(string reason) => new(0, InvalidKeyCode, reason);

    public static StorageError InvalidMetadata(string reason) => new(0, InvalidMetadataCode, reason);

    public static StorageError TooLarge(long limit) =>
        new(0, TooLargeCode, $"Object exceeds the {limit.ToString(CultureInfo.InvariantCulture)}-byte limit.");

    public static StorageError Io(string detail) => new(0, IoCode, detail);

    public static StorageError ChecksumMismatch(string expected, string actual) =>
        new(0, ChecksumMismatchCode, $"Object checksum {actual} does not match expected {expected}.");

    public static StorageError Timeout(TimeSpan limit) =>
        new(0, TimeoutCode, $"Object storage request exceeded {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s.");

    public static StorageError Transport(string detail) => new(0, TransportCode, detail);

    public static StorageError MalformedResponse(int statusCode, string detail) =>
        new(statusCode, MalformedResponseCode, detail);
}

public readonly union ObjectPutOutcome(ObjectPutResult, StorageError);

public readonly union ObjectStreamOutcome(
    ObjectStreamReader,
    ObjectNotFound,
    ObjectNotModified,
    ObjectPreconditionFailed,
    ObjectRangeNotSatisfiable,
    StorageError);

public readonly union ObjectFileOutcome(ObjectDownloaded, ObjectNotFound, StorageError);

public readonly union ObjectBytesOutcome(ObjectBytes, ObjectNotFound, StorageError);

public readonly union ObjectHeadOutcome(ObjectHead, ObjectNotFound, StorageError);

public readonly union ObjectDeleteOutcome(ObjectDeleted, StorageError);

public readonly union BatchDeleteOutcome(BatchDeleteResult, StorageError);

public readonly union ObjectListPageOutcome(ObjectListPage, StorageError);

public readonly union ObjectListOutcome(ObjectListResult, StorageError);

public readonly union ObjectCopyOutcome(ObjectCopied, ObjectNotFound, StorageError);

public readonly union MultipartStartOutcome(MultipartStarted, StorageError);

public readonly union MultipartPartOutcome(MultipartPartUploaded, StorageError);

public readonly union MultipartCompleteOutcome(MultipartCompleted, StorageError);
