namespace TerraScale.Server.Infrastructure.ObjectStorage;

public readonly record struct S3ObjectPut(string Key, long SizeBytes, string ETag, string Sha256);

public readonly record struct S3ObjectDownloaded(string Key, string FilePath, long SizeBytes, string ETag, string Sha256);

public readonly record struct S3ObjectBytes(string Key, byte[] Content, string ContentType, string ETag);

public readonly record struct S3ObjectMeta(
    string Key,
    long SizeBytes,
    string ContentType,
    string ETag,
    DateTimeOffset? LastModified,
    IReadOnlyDictionary<string, string> Metadata);

public readonly record struct S3ObjectSummary(string Key, long SizeBytes, string ETag, DateTimeOffset? LastModified);

public readonly record struct S3ObjectList(IReadOnlyList<S3ObjectSummary> Objects, bool IsTruncated);

public readonly record struct S3NotFound(string Key);

public readonly record struct S3Deleted(string Key);

public readonly record struct S3Error(int StatusCode, string Code, string Detail)
{
    public const string DisabledCode = "StorageDisabled";
    public const string InvalidKeyCode = "InvalidKey";
    public const string InvalidMetadataCode = "InvalidMetadata";
    public const string TooLargeCode = "ObjectTooLarge";
    public const string TimeoutCode = "RequestTimeout";
    public const string TransportCode = "TransportError";
    public const string IoCode = "IoError";
    public const string RedirectCode = "UnexpectedRedirect";
    public const string MalformedResponseCode = "MalformedResponse";

    public static S3Error Disabled { get; } = new(0, DisabledCode, "Object storage is not configured.");

    public static S3Error InvalidKey(string reason) => new(0, InvalidKeyCode, reason);

    public static S3Error TooLarge(long maxBytes) => new(0, TooLargeCode, $"Object exceeds the {maxBytes}-byte limit.");

    public static S3Error Io(string detail) => new(0, IoCode, detail);
}

public readonly union S3PutOutcome(S3ObjectPut, S3Error);

public readonly union S3GetFileOutcome(S3ObjectDownloaded, S3NotFound, S3Error);

public readonly union S3GetBytesOutcome(S3ObjectBytes, S3NotFound, S3Error);

public readonly union S3HeadOutcome(S3ObjectMeta, S3NotFound, S3Error);

public readonly union S3DeleteOutcome(S3Deleted, S3Error);

public readonly union S3ListOutcome(S3ObjectList, S3Error);
