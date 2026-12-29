using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Hosting.Files;

public sealed class FilesModule(
    AppUploadTarget uploads,
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    ReplicatedBlobSync blobSync,
    PlatformEventBus events,
    TimeProvider timeProvider) : IAppHostModule
{
    public const string ModuleName = "ts_files";

    private const int DefaultListLimit = 100;

    internal readonly record struct ResolvedBucket(string ProjectId, string Binding, string BucketName);

    private sealed record FileObjectMeta(
        string Key,
        long SizeBytes,
        string Sha256,
        string ContentType,
        string Etag,
        DateTimeOffset UpdatedAt);

    private sealed record FileListResult(IReadOnlyList<FileObjectMeta> Items, string? NextCursor);

    private sealed record FileDeleteResult(bool Deleted);

    public string Name => ModuleName;

    public async ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (invocation is null || request is null)
        {
            return HostFailure.Invalid("Invalid host call.");
        }

        if (request.Body.Length > AppPlatformLimits.MaxFileCallBytes)
        {
            return HostFailure.Limit("File call payload exceeds the limit.");
        }

        if (request.Meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("Request metadata must be an object.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        try
        {
            return request.Op switch
            {
                "put" => await PutAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "get" => await GetAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "head" => await HeadAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "list" => await ListAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "delete" => await DeleteAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                _ => HostFailure.Invalid("Unsupported file operation."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    internal static ResolvedBucket? ResolveBucket(AppInvocation invocation, string? bindingName, bool write)
    {
        var projectId = invocation.Key?.ProjectId;
        if (string.IsNullOrEmpty(projectId)
            || !Identifiers.IsValidDocumentId(projectId)
            || PlatformIdentity.IsPlatformProject(projectId)
            || string.IsNullOrEmpty(bindingName)
            || invocation.Manifest?.Buckets is null
            || !invocation.Manifest.Buckets.TryGetValue(bindingName, out var binding)
            || !Identifiers.IsValidName(binding.Name)
            || FileCatalogStore.IsInternalBucket(binding.Name)
            || string.Equals(binding.Name, AppBlobs.BucketName, StringComparison.Ordinal)
            || (write && binding.Access != AppAccess.Write))
        {
            return null;
        }

        return new ResolvedBucket(projectId, bindingName, binding.Name);
    }

    internal static HostFailure BucketError(AppInvocation invocation, string? bindingName, bool write)
    {
        var projectId = invocation.Key?.ProjectId;
        if (string.IsNullOrEmpty(projectId)
            || !Identifiers.IsValidDocumentId(projectId)
            || PlatformIdentity.IsPlatformProject(projectId))
        {
            return HostFailure.Forbidden("Project is not accessible.");
        }

        if (string.IsNullOrEmpty(bindingName))
        {
            return HostFailure.Invalid("Bucket binding is required.");
        }

        if (invocation.Manifest?.Buckets is null || !invocation.Manifest.Buckets.TryGetValue(bindingName, out var binding))
        {
            return HostFailure.Forbidden("Bucket binding is not declared.");
        }

        if (FileCatalogStore.IsInternalBucket(binding.Name)
            || string.Equals(binding.Name, AppBlobs.BucketName, StringComparison.Ordinal)
            || !Identifiers.IsValidName(binding.Name))
        {
            return HostFailure.Forbidden("Bucket is not accessible.");
        }

        if (write && binding.Access != AppAccess.Write)
        {
            return HostFailure.Forbidden("Bucket binding is read-only.");
        }

        return HostFailure.Forbidden("Bucket is not accessible.");
    }

    private async ValueTask<HostCallResult> PutAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: true, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(request.Meta, out var key, out var keyFailure))
        {
            return keyFailure!;
        }

        if (!TryReadOptionalString(request.Meta, "contentType", out var contentType))
        {
            return HostFailure.Invalid("contentType must be a string.");
        }

        if (!TryReadIfNoneMatch(request.Meta, out var ifNoneMatch))
        {
            return HostFailure.Invalid("Invalid ifNoneMatch value.");
        }

        using var bodyStream = new ReadOnlyMemoryStream(request.Body);
        var conditions = new ObjectWriteConditions(default, ifNoneMatch, null);
        return await uploads.StoreAsync(
            invocation,
            resolved.Binding,
            key,
            bodyStream,
            contentType,
            AppPlatformLimits.MaxFileCallBytes,
            request.Body.Length,
            conditions,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppStoredUpload stored => new HostAnswer(ToJson(ToMeta(stored.Record))),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> GetAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: false, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(request.Meta, out var key, out var keyFailure))
        {
            return keyFailure!;
        }

        if (!TryReadOptionalNonNegativeInt64(request.Meta, "offset", out var offset)
            || !TryReadOptionalNonNegativeInt64(request.Meta, "length", out var length))
        {
            return HostFailure.Invalid("offset and length must be non-negative integers.");
        }

        if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }

        var bucketLookup = await catalog.GetBucketByNameAsync(resolved.ProjectId, resolved.BucketName, cancellationToken).ConfigureAwait(false);
        if (bucketLookup is not FileBucketRecord)
        {
            return bucketLookup switch
            {
                FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                FileBucketRecord => HostFailure.Internal(),
            };
        }

        var objectLookup = await catalog.GetObjectByNameAsync(resolved.ProjectId, resolved.BucketName, key, cancellationToken).ConfigureAwait(false);
        var record = objectLookup switch
        {
            FileObjectRecord found => found,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (record is null)
        {
            return objectLookup switch
            {
                FileCatalogNotFound => HostFailure.Missing("Object not found."),
                FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                FileObjectRecord => HostFailure.Internal(),
            };
        }

        var start = offset ?? 0L;
        if (length == 0)
        {
            return start <= record.SizeBytes
                ? new HostAnswer(ToJson(ToMeta(record)), ReadOnlyMemory<byte>.Empty)
                : HostFailure.Invalid("Range is not satisfiable.");
        }

        ByteRange? range = null;
        long expectedLength;
        if (offset is not null || length is not null)
        {
            if (record.SizeBytes == 0)
            {
                return start == 0
                    ? new HostAnswer(ToJson(ToMeta(record)), ReadOnlyMemory<byte>.Empty)
                    : HostFailure.Invalid("Range is not satisfiable.");
            }

            if (start >= record.SizeBytes)
            {
                return HostFailure.Invalid("Range is not satisfiable.");
            }

            if (length is { } len)
            {
                if (start > long.MaxValue - (len - 1))
                {
                    return HostFailure.Invalid("Range is not satisfiable.");
                }

                var end = Math.Min(start + len - 1, record.SizeBytes - 1);
                range = new ByteRange(start, end);
                expectedLength = end - start + 1;
            }
            else
            {
                range = new ByteRange(start, null);
                expectedLength = record.SizeBytes - start;
            }
        }
        else
        {
            expectedLength = record.SizeBytes;
        }

        if (expectedLength > AppPlatformLimits.MaxFileCallBytes)
        {
            return HostFailure.Limit("File response exceeds the limit.");
        }

        return await ReadObjectBytesAsync(record, range, (int)expectedLength, allowFetch: true, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<HostCallResult> ReadObjectBytesAsync(
        FileObjectRecord record,
        ByteRange? range,
        int expectedLength,
        bool allowFetch,
        CancellationToken cancellationToken)
    {
        var opened = await files.OpenReadStreamAsync(record, range, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            FileDownloadStream download => await DrainDownloadAsync(record, download, expectedLength, cancellationToken).ConfigureAwait(false),
            FileBlobNotFound when allowFetch => await blobSync.FetchForReadAsync(record, cancellationToken).ConfigureAwait(false) switch
            {
                BlobFetched => await ReadObjectBytesAsync(record, range, expectedLength, allowFetch: false, cancellationToken).ConfigureAwait(false),
                BlobFetchPending => HostFailure.Unavailable("File bytes are temporarily unavailable."),
                BlobFetchFailed => HostFailure.Unavailable("File bytes are unavailable."),
            },
            FileBlobNotFound => HostFailure.Unavailable("File bytes are unavailable."),
            FileBlobRangeNotSatisfiable => HostFailure.Invalid("Range is not satisfiable."),
            FileBlobInvalidKey => HostFailure.Invalid("Invalid object key."),
            FileBlobIoFailure => HostFailure.Unavailable("File storage is unavailable."),
        };
    }

    private static async ValueTask<HostCallResult> DrainDownloadAsync(
        FileObjectRecord record,
        FileDownloadStream download,
        int expectedLength,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = download;
            if (stream.ContentLength != expectedLength || stream.ContentLength > AppPlatformLimits.MaxFileCallBytes)
            {
                return HostFailure.Unavailable("File bytes are unavailable.");
            }

            if (expectedLength == 0)
            {
                return new HostAnswer(ToJson(ToMeta(record)), ReadOnlyMemory<byte>.Empty);
            }

            var buffer = new byte[expectedLength];
            var read = await stream.Content.ReadAtLeastAsync(buffer, expectedLength, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read != expectedLength)
            {
                return HostFailure.Unavailable("File bytes are unavailable.");
            }

            return new HostAnswer(ToJson(ToMeta(record)), buffer);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }
    }

    private async ValueTask<HostCallResult> HeadAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: false, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(request.Meta, out var key, out var keyFailure))
        {
            return keyFailure!;
        }

        if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }

        var bucketLookup = await catalog.GetBucketByNameAsync(resolved.ProjectId, resolved.BucketName, cancellationToken).ConfigureAwait(false);
        if (bucketLookup is not FileBucketRecord)
        {
            return bucketLookup switch
            {
                FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                FileBucketRecord => HostFailure.Internal(),
            };
        }

        return await catalog.GetObjectByNameAsync(resolved.ProjectId, resolved.BucketName, key, cancellationToken).ConfigureAwait(false) switch
        {
            FileObjectRecord found => new HostAnswer(ToJson(ToMeta(found))),
            FileCatalogNotFound => new HostAnswer(NullJson()),
            FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
        };
    }

    private async ValueTask<HostCallResult> ListAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: false, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadOptionalString(request.Meta, "prefix", out var rawPrefix))
        {
            return HostFailure.Invalid("prefix must be a string.");
        }

        var prefix = ObjectKeys.ValidatePrefix(rawPrefix) switch
        {
            ValidObjectKey valid => valid.Value,
            InvalidObjectKey => null,
        };
        if (prefix is null)
        {
            return HostFailure.Invalid("Invalid prefix.");
        }

        if (!TryReadOptionalNonNegativeInt64(request.Meta, "limit", out var rawLimit))
        {
            return HostFailure.Invalid("limit must be an integer.");
        }

        var limit = rawLimit switch
        {
            null => DefaultListLimit,
            >= 1 and <= CursorPagination.MaxLimit => (int)rawLimit.Value,
            _ => -1,
        };
        if (limit < 0)
        {
            return HostFailure.Invalid("limit is out of range.");
        }

        if (!TryReadOptionalString(request.Meta, "cursor", out var cursor))
        {
            return HostFailure.Invalid("cursor must be a string.");
        }

        if (cursor is { Length: > 0 } && !FileCatalogStore.TryDecodeCursor(cursor, out _, out _))
        {
            return HostFailure.Invalid("Invalid cursor.");
        }

        if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }

        var bucketLookup = await catalog.GetBucketByNameAsync(resolved.ProjectId, resolved.BucketName, cancellationToken).ConfigureAwait(false);
        var bucket = bucketLookup switch
        {
            FileBucketRecord found => found,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (bucket is null)
        {
            return bucketLookup switch
            {
                FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                FileBucketRecord => HostFailure.Internal(),
            };
        }

        return await catalog.ListObjectsAsync(
            bucket.Id,
            prefix.Length > 0 ? prefix : null,
            delimiter: null,
            limit,
            cursor is { Length: > 0 } ? cursor : null,
            cancellationToken).ConfigureAwait(false) switch
        {
            FileObjectListPage page => new HostAnswer(ToJson(new FileListResult(
                page.Items.Select(ToMeta).ToArray(),
                page.NextCursor))),
            FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
        };
    }

    private async ValueTask<HostCallResult> DeleteAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: true, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(request.Meta, out var key, out var keyFailure))
        {
            return keyFailure!;
        }

        if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }

        if (catalog.LocalWritesSealed)
        {
            return HostFailure.Unavailable("File storage is temporarily read-only.");
        }

        var bucketLookup = await catalog.GetBucketByNameAsync(resolved.ProjectId, resolved.BucketName, cancellationToken).ConfigureAwait(false);
        var bucket = bucketLookup switch
        {
            FileBucketRecord found => found,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (bucket is null)
        {
            return bucketLookup switch
            {
                FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                FileBucketRecord => HostFailure.Internal(),
            };
        }

        var projectOutcome = await system.GetProjectAsync(resolved.ProjectId, cancellationToken).ConfigureAwait(false);
        var project = projectOutcome switch
        {
            ProjectInfo info => info,
            SystemNotFound => null,
            SystemStorageError => null,
        };
        if (project is null)
        {
            return projectOutcome switch
            {
                SystemNotFound => HostFailure.Missing("Project not found."),
                SystemStorageError => HostFailure.Unavailable("File storage is unavailable."),
                ProjectInfo => HostFailure.Internal(),
            };
        }

        return await catalog.DeleteObjectAsync(bucket.Id, key, new ObjectWriteConditions(default, default, null), cancellationToken).ConfigureAwait(false) switch
        {
            DeletedObjectResult deleted => CompleteDelete(project, resolved.BucketName, deleted.Key),
            FileCatalogNotFound => new HostAnswer(ToJson(new FileDeleteResult(false))),
            FileCatalogPreconditionFailed => HostFailure.Precondition("Object precondition failed."),
            FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
        };
    }

    private HostAnswer CompleteDelete(ProjectInfo project, string bucketName, string key)
    {
        billing.InvalidateProjectStorageQuota(project.OwnerId, project.Id);
        files.SignalDeleteJobs();
        events.Publish(new FileDeletedEvent(project.Id, bucketName, key, timeProvider.GetUtcNow()));
        return new HostAnswer(ToJson(new FileDeleteResult(true)));
    }

    private static bool TryReadBucket(
        AppInvocation invocation,
        JsonElement meta,
        bool write,
        out ResolvedBucket resolved,
        out HostFailure? failure)
    {
        resolved = default;
        if (!TryReadOptionalString(meta, "bucket", out var bindingName) || string.IsNullOrEmpty(bindingName))
        {
            failure = HostFailure.Invalid("bucket is required.");
            return false;
        }

        if (ResolveBucket(invocation, bindingName, write) is not { } match)
        {
            failure = BucketError(invocation, bindingName, write);
            return false;
        }

        resolved = match;
        failure = null;
        return true;
    }

    private static bool TryReadKey(JsonElement meta, out string key, out HostFailure? failure)
    {
        key = string.Empty;
        if (!TryReadOptionalString(meta, "key", out var raw) || raw is null)
        {
            failure = HostFailure.Invalid("key is required.");
            return false;
        }

        var validated = ObjectKeys.Validate(raw) switch
        {
            ValidObjectKey valid => valid.Value,
            InvalidObjectKey => null,
        };
        if (validated is null)
        {
            failure = HostFailure.Invalid("Invalid object key.");
            return false;
        }

        key = validated;
        failure = null;
        return true;
    }

    private static bool TryReadOptionalString(JsonElement meta, string propertyName, out string? value)
    {
        value = null;
        if (!meta.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    private static bool TryReadOptionalNonNegativeInt64(JsonElement meta, string propertyName, out long? value)
    {
        value = null;
        if (!meta.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var parsed) || parsed < 0)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryReadIfNoneMatch(JsonElement meta, out StringValues value)
    {
        value = default;
        if (!meta.TryGetProperty("ifNoneMatch", out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.False)
        {
            return true;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = new StringValues("*");
                return true;
            case JsonValueKind.String:
                var text = element.GetString();
                if (string.IsNullOrEmpty(text))
                {
                    return false;
                }

                value = new StringValues(text);
                return true;
            default:
                return false;
        }
    }

    private static FileObjectMeta ToMeta(FileObjectRecord record) =>
        new(
            record.Key,
            record.SizeBytes,
            record.Sha256,
            record.ContentType,
            record.ETag,
            record.UpdatedAt.ToUniversalTime());

    private static JsonElement ToJson<T>(T value) =>
        JsonSerializer.SerializeToElement(value, HostingJson.Options);

    private static JsonElement NullJson()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }

    private sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> memory) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => memory.Length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > memory.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                _position = (int)value;
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = memory.Span[_position..];
            var toCopy = Math.Min(remaining.Length, buffer.Length);
            remaining[..toCopy].CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
        {
            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => memory.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            Position = next;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
