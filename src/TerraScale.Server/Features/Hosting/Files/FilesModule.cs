using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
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
    ReplicationCoordinator coordinator,
    TimeProvider timeProvider) : IAppHostModule
{
    public const string ModuleName = "ts_files";

    private const int DefaultListLimit = 100;

    internal readonly record struct ResolvedBucket(string ProjectId, string Binding, string BucketName, string TenantPrefix);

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
            var slot = request.Op is "put" or "delete" ? coordinator.BeginCommitScope() : null;
            var result = request.Op switch
            {
                "put" => await PutAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "get" => await GetAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "head" => await HeadAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "list" => await ListAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                "delete" => await DeleteAsync(invocation, request, cancellationToken).ConfigureAwait(false),
                _ => HostFailure.Invalid("Unsupported file operation."),
            };

            if (slot is not null)
            {
                AppBookmarks.Record(invocation, slot, FileCatalogStore.BookmarkDatabaseKey);
            }

            return result;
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
            || (binding.Scope == AppDataScope.Unscoped && invocation.Manifest.Tenancy?.Required == true)
            || (write && (binding.Access != AppAccess.Write || binding.Scope == AppDataScope.Shared)))
        {
            return null;
        }

        var tenantPrefix = string.Empty;
        if (binding.Scope == AppDataScope.Tenant)
        {
            var tenantId = invocation.Tenant?.Id;
            if (string.IsNullOrEmpty(tenantId) || !Identifiers.IsValidDocumentId(tenantId))
            {
                return null;
            }

            tenantPrefix = $"tenants/{tenantId}/";
        }

        return new ResolvedBucket(projectId, bindingName, binding.Name, tenantPrefix);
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

        if (binding.Scope == AppDataScope.Unscoped && invocation.Manifest.Tenancy?.Required == true)
        {
            return HostFailure.Forbidden("Bucket binding requires a scope.");
        }

        if (write && (binding.Access != AppAccess.Write || binding.Scope == AppDataScope.Shared))
        {
            return HostFailure.Forbidden("Bucket binding is read-only.");
        }

        if (binding.Scope == AppDataScope.Tenant)
        {
            var tenantId = invocation.Tenant?.Id;
            if (string.IsNullOrEmpty(tenantId) || !Identifiers.IsValidDocumentId(tenantId))
            {
                return HostFailure.Forbidden("Tenant is required for this bucket.");
            }
        }

        return HostFailure.Forbidden("Bucket is not accessible.");
    }

    private async ValueTask<HostCallResult> PutAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: true, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(resolved, request.Meta, out var guestKey, out _, out var keyFailure))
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

        using var bodyStream = new AppUploadTarget.ReadOnlyMemoryStream(request.Body);
        var conditions = new ObjectWriteConditions(default, ifNoneMatch, null);
        return await uploads.StoreAsync(
            invocation,
            resolved.Binding,
            guestKey,
            bodyStream,
            contentType,
            AppPlatformLimits.MaxFileCallBytes,
            request.Body.Length,
            conditions,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppStoredUpload stored => FormatMetaAnswer(stored.Record, resolved.TenantPrefix),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> GetAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: false, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(resolved, request.Meta, out _, out var storageKey, out var keyFailure))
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

        var objectLookup = await catalog.GetObjectByNameAsync(resolved.ProjectId, resolved.BucketName, storageKey, cancellationToken).ConfigureAwait(false);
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

        var meta = TryToMeta(record, resolved.TenantPrefix);
        if (meta is null)
        {
            return HostFailure.Internal();
        }

        var start = offset ?? 0L;
        if (length == 0)
        {
            return start <= record.SizeBytes
                ? new HostAnswer(ToJson(meta), ReadOnlyMemory<byte>.Empty)
                : HostFailure.Invalid("Range is not satisfiable.");
        }

        ByteRange? range = null;
        long expectedLength;
        if (offset is not null || length is not null)
        {
            if (record.SizeBytes == 0)
            {
                return start == 0
                    ? new HostAnswer(ToJson(meta), ReadOnlyMemory<byte>.Empty)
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

        return await ReadObjectBytesAsync(record, meta, range, (int)expectedLength, allowFetch: true, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<HostCallResult> ReadObjectBytesAsync(
        FileObjectRecord record,
        FileObjectMeta meta,
        ByteRange? range,
        int expectedLength,
        bool allowFetch,
        CancellationToken cancellationToken)
    {
        var opened = await files.OpenReadStreamAsync(record, range, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            FileDownloadStream download => await DrainDownloadAsync(meta, download, expectedLength, cancellationToken).ConfigureAwait(false),
            FileBlobNotFound when allowFetch => await blobSync.FetchForReadAsync(record, cancellationToken).ConfigureAwait(false) switch
            {
                BlobFetched => await ReadObjectBytesAsync(record, meta, range, expectedLength, allowFetch: false, cancellationToken).ConfigureAwait(false),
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
        FileObjectMeta meta,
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
                return new HostAnswer(ToJson(meta), ReadOnlyMemory<byte>.Empty);
            }

            var buffer = new byte[expectedLength];
            var read = await stream.Content.ReadAtLeastAsync(buffer, expectedLength, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read != expectedLength)
            {
                return HostFailure.Unavailable("File bytes are unavailable.");
            }

            return new HostAnswer(ToJson(meta), buffer);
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

        if (!TryReadKey(resolved, request.Meta, out _, out var storageKey, out var keyFailure))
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

        return await catalog.GetObjectByNameAsync(resolved.ProjectId, resolved.BucketName, storageKey, cancellationToken).ConfigureAwait(false) switch
        {
            FileObjectRecord found => FormatMetaAnswer(found, resolved.TenantPrefix),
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

        if (!AppUploadTarget.TryToStoragePrefix(resolved, rawPrefix, out var storagePrefix))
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

        if (!TryReadOptionalString(request.Meta, "cursor", out var rawCursor))
        {
            return HostFailure.Invalid("cursor must be a string.");
        }

        string? storageCursor = null;
        if (rawCursor is { Length: > 0 })
        {
            if (!FileCatalogStore.TryDecodeCursor(rawCursor, out var decodedCursorKey, out var cursorIsPrefix))
            {
                return HostFailure.Invalid("Invalid cursor.");
            }

            if (resolved.TenantPrefix.Length > 0)
            {
                if (cursorIsPrefix || !AppUploadTarget.TryToStorageKey(resolved, decodedCursorKey, out _, out var prefixedCursorKey))
                {
                    return HostFailure.Invalid("Invalid cursor.");
                }

                storageCursor = FileCatalogStore.EncodeKeyCursor(prefixedCursorKey);
            }
            else
            {
                storageCursor = rawCursor;
            }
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
            storagePrefix.Length > 0 ? storagePrefix : null,
            delimiter: null,
            limit,
            storageCursor,
            cancellationToken).ConfigureAwait(false) switch
        {
            FileObjectListPage page => FormatListAnswer(page, resolved.TenantPrefix),
            FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
        };
    }

    private async ValueTask<HostCallResult> DeleteAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadBucket(invocation, request.Meta, write: true, out var resolved, out var bucketFailure))
        {
            return bucketFailure!;
        }

        if (!TryReadKey(resolved, request.Meta, out _, out var storageKey, out var keyFailure))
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

        return await catalog.DeleteObjectAsync(bucket.Id, storageKey, new ObjectWriteConditions(default, default, null), cancellationToken).ConfigureAwait(false) switch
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

    private static bool TryReadKey(
        ResolvedBucket resolved,
        JsonElement meta,
        out string guestKey,
        out string storageKey,
        out HostFailure? failure)
    {
        guestKey = string.Empty;
        storageKey = string.Empty;
        if (!TryReadOptionalString(meta, "key", out var raw) || raw is null)
        {
            failure = HostFailure.Invalid("key is required.");
            return false;
        }

        if (!AppUploadTarget.TryToStorageKey(resolved, raw, out guestKey, out storageKey))
        {
            failure = HostFailure.Invalid("Invalid object key.");
            return false;
        }

        failure = null;
        return true;
    }

    private static HostCallResult FormatMetaAnswer(FileObjectRecord record, string tenantPrefix)
    {
        var meta = TryToMeta(record, tenantPrefix);
        return meta is null ? HostFailure.Internal() : new HostAnswer(ToJson(meta));
    }

    private static HostCallResult FormatListAnswer(FileObjectListPage page, string tenantPrefix)
    {
        var items = new FileObjectMeta[page.Items.Count];
        for (var i = 0; i < page.Items.Count; i++)
        {
            var meta = TryToMeta(page.Items[i], tenantPrefix);
            if (meta is null)
            {
                return HostFailure.Internal();
            }

            items[i] = meta;
        }

        string? nextCursor = null;
        if (page.NextCursor is { Length: > 0 } rawNext)
        {
            if (tenantPrefix.Length > 0)
            {
                if (!FileCatalogStore.TryDecodeCursor(rawNext, out var nextKey, out var nextIsPrefix)
                    || nextIsPrefix
                    || nextKey is null
                    || AppUploadTarget.StripTenantPrefix(nextKey, tenantPrefix) is not { } strippedNext)
                {
                    return HostFailure.Internal();
                }

                nextCursor = FileCatalogStore.EncodeKeyCursor(strippedNext);
            }
            else
            {
                nextCursor = rawNext;
            }
        }

        return new HostAnswer(ToJson(new FileListResult(items, nextCursor)));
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

    private static FileObjectMeta? TryToMeta(FileObjectRecord record, string tenantPrefix)
    {
        var key = AppUploadTarget.StripTenantPrefix(record.Key, tenantPrefix);
        return key is null
            ? null
            : new FileObjectMeta(
                key,
                record.SizeBytes,
                record.Sha256,
                record.ContentType,
                record.ETag,
                record.UpdatedAt.ToUniversalTime());
    }

    private static JsonElement ToJson<T>(T value) =>
        JsonSerializer.SerializeToElement(value, HostingJson.Options);

    private static JsonElement NullJson()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }
}
