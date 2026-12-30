using System.Buffers;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Primitives;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Files;

public sealed record AppStoredUpload(
    string Key,
    long SizeBytes,
    string Sha256,
    string ContentType,
    FileObjectRecord Record);

public readonly union AppUploadOutcome(AppStoredUpload, HostFailure);

public sealed class AppUploadTarget(
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    PlatformEventBus events,
    TimeProvider timeProvider)
{
    public ValueTask<AppUploadOutcome> StoreAsync(
        AppInvocation invocation,
        string bucketBinding,
        string key,
        Stream content,
        string? contentType,
        long maxBytes,
        CancellationToken cancellationToken) =>
        StoreAsync(
            invocation,
            bucketBinding,
            key,
            content,
            contentType,
            maxBytes,
            declaredLength: null,
            conditions: default,
            cancellationToken);

    private static readonly SearchValues<char> LookalikePathChars = SearchValues.Create([
        '\u2044', '\u2215', '\u29F5', '\u29F8', '\u29F9',
        '\uFF0F', '\uFF3C', '\uFF0E', '\u3002', '\uFE52', '\uFE68',
    ]);

    internal static string? ResolveStorageKey(AppInvocation invocation, string bucketBinding, string guestKey)
    {
        if (FilesModule.ResolveBucket(invocation, bucketBinding, write: true) is not { } resolved)
        {
            return null;
        }

        return TryToStorageKey(resolved, guestKey, out _, out var storageKey)
            ? storageKey
            : null;
    }

    internal static bool TryToStorageKey(
        FilesModule.ResolvedBucket resolved,
        string? rawGuestKey,
        out string guestKey,
        out string storageKey)
    {
        guestKey = string.Empty;
        storageKey = string.Empty;
        if (rawGuestKey is null || ObjectKeys.Validate(rawGuestKey) is InvalidObjectKey)
        {
            return false;
        }

        if (resolved.TenantPrefix.Length > 0 && HasHostileKeyTricks(rawGuestKey, allowTrailingSlash: false))
        {
            return false;
        }

        var full = resolved.TenantPrefix.Length == 0
            ? rawGuestKey
            : resolved.TenantPrefix + rawGuestKey;

        if (ObjectKeys.Validate(full) is InvalidObjectKey)
        {
            return false;
        }

        if (resolved.TenantPrefix.Length > 0 && !full.StartsWith(resolved.TenantPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        guestKey = rawGuestKey;
        storageKey = full;
        return true;
    }

    internal static bool TryToStoragePrefix(
        FilesModule.ResolvedBucket resolved,
        string? rawGuestPrefix,
        out string storagePrefix)
    {
        storagePrefix = string.Empty;
        var prefix = rawGuestPrefix ?? string.Empty;
        if (ObjectKeys.ValidatePrefix(prefix) is InvalidObjectKey)
        {
            return false;
        }

        if (resolved.TenantPrefix.Length > 0 && prefix.Length > 0)
        {
            if (!IsSafeNormalizedStructure(prefix, allowTrailingSlash: true)
                || HasHostileKeyTricks(prefix, allowTrailingSlash: true))
            {
                return false;
            }
        }

        var full = resolved.TenantPrefix.Length == 0
            ? prefix
            : resolved.TenantPrefix + prefix;

        if (ObjectKeys.ValidatePrefix(full) is InvalidObjectKey)
        {
            return false;
        }

        if (resolved.TenantPrefix.Length > 0 && !full.StartsWith(resolved.TenantPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        storagePrefix = full;
        return true;
    }

    internal static string? StripTenantPrefix(string storageKey, string tenantPrefix)
    {
        if (tenantPrefix.Length == 0)
        {
            return storageKey;
        }

        if (!storageKey.StartsWith(tenantPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var stripped = storageKey[tenantPrefix.Length..];
        return stripped.Length > 0 ? stripped : null;
    }

    public async ValueTask<AppUploadOutcome> StoreAsync(
        AppInvocation invocation,
        string bucketBinding,
        string key,
        Stream content,
        string? contentType,
        long maxBytes,
        long? declaredLength,
        ObjectWriteConditions conditions,
        CancellationToken cancellationToken)
    {
        if (invocation is null || content is null || maxBytes <= 0)
        {
            return HostFailure.Invalid("Invalid upload request.");
        }

        if (declaredLength is { } declared && (declared < 0 || declared > maxBytes))
        {
            return declared < 0
                ? HostFailure.Invalid("Upload length must be non-negative.")
                : HostFailure.Limit("Object exceeds the allowed size.");
        }

        if (FilesModule.ResolveBucket(invocation, bucketBinding, write: true) is not { } resolved)
        {
            return FilesModule.BucketError(invocation, bucketBinding, write: true);
        }

        if (!TryToStorageKey(resolved, key, out var guestKey, out var storageKey))
        {
            return HostFailure.Invalid("Invalid object key.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostFailure.Unavailable("File storage is unavailable.");
            }

            if (catalog.LocalWritesSealed)
            {
                return HostFailure.Unavailable("File storage is temporarily read-only.");
            }

            var targetOutcome = await catalog.GetBucketAndObjectAsync(resolved.ProjectId, resolved.BucketName, storageKey, cancellationToken).ConfigureAwait(false);
            var target = targetOutcome switch
            {
                CatalogUploadTarget found => found,
                FileCatalogNotFound => default,
                FileCatalogStorageError => default,
            };
            if (targetOutcome is not CatalogUploadTarget)
            {
                return targetOutcome switch
                {
                    FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                    FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                    CatalogUploadTarget => HostFailure.Internal(),
                };
            }

            if (ObjectHttp.FailsWritePrecondition(conditions, target.ExistingObject?.Sha256, target.ExistingObject?.UpdatedAt ?? default))
            {
                return HostFailure.Precondition("Object precondition failed.");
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

            var reserved = await billing.ReserveUploadStorageAsync(
                project.OwnerId,
                resolved.ProjectId,
                declaredLength,
                maxBytes,
                QuotaReservingStream.SliceBytes,
                target.ExistingObject?.SizeBytes ?? 0L,
                cancellationToken).ConfigureAwait(false);
            return reserved switch
            {
                UploadStorageReservation granted => await UploadReservedAsync(
                    resolved.ProjectId,
                    project.OwnerId,
                    target.Bucket,
                    guestKey,
                    storageKey,
                    content,
                    ObjectContentTypes.Normalize(contentType),
                    maxBytes,
                    declaredLength,
                    conditions,
                    granted.Reservation,
                    cancellationToken).ConfigureAwait(false),
                PlanLimitExceeded => HostFailure.Quota("Project storage quota exceeded."),
                BillingStorageError => HostFailure.Unavailable("File storage is unavailable."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<AppUploadOutcome> UploadReservedAsync(
        string projectId,
        string ownerId,
        FileBucketRecord bucket,
        string guestKey,
        string storageKey,
        Stream content,
        string contentType,
        long maxBytes,
        long? declaredLength,
        ObjectWriteConditions conditions,
        StorageReservation reservation,
        CancellationToken cancellationToken)
    {
        var isChunked = declaredLength is null;
        QuotaReservingStream? quotaStream = null;
        var body = content;
        if (isChunked)
        {
            quotaStream = new QuotaReservingStream(
                content,
                billing,
                ownerId,
                projectId,
                maxBytes,
                reservation,
                leaveOpen: true);
            body = quotaStream;
        }

        try
        {
            var cap = isChunked ? maxBytes : Math.Min(maxBytes, reservation.Bytes);
            var uploaded = await files.UploadStreamAsync(
                projectId,
                bucket,
                storageKey,
                body,
                contentType,
                declaredLength,
                cap,
                conditions,
                reservation.ReplacementBytes,
                cancellationToken).ConfigureAwait(false);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(projectId, bucket.Name, guestKey, rec),
                FileBlobTooLarge when !isChunked && cap < maxBytes => HostFailure.Quota("Project storage quota exceeded."),
                FileBlobTooLarge => HostFailure.Limit("Object exceeds the allowed size."),
                FileCatalogConflict => HostFailure.Conflict("Object changed during upload."),
                FileBlobPreconditionFailed => HostFailure.Precondition("Object precondition failed."),
                FileBlobInvalidKey => HostFailure.Invalid("Invalid object key."),
                FileBlobNotFound => HostFailure.Missing("Bucket not found."),
                FileBlobIoFailure => HostFailure.Unavailable("File storage is unavailable."),
            };
        }
        catch (StorageLimitExceededException)
        {
            return HostFailure.Quota("Project storage quota exceeded.");
        }
        catch (StorageReservationErrorException)
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }
        catch (ClientUploadAbortedException)
        {
            return HostFailure.Invalid("Upload was interrupted.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
        finally
        {
            if (quotaStream is not null)
            {
                await quotaStream.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                reservation.Dispose();
            }
        }
    }

    private AppStoredUpload Uploaded(string projectId, string bucketName, string guestKey, FileObjectRecord record)
    {
        events.Publish(new FileUploadedEvent(projectId, bucketName, record.Key, record.SizeBytes, timeProvider.GetUtcNow()));
        return new AppStoredUpload(guestKey, record.SizeBytes, record.Sha256, record.ContentType, record);
    }

    private static bool HasHostileKeyTricks(string value, bool allowTrailingSlash)
    {
        if (!value.IsNormalized(NormalizationForm.FormC) || HasDisallowedUnicodeChars(value))
        {
            return true;
        }

        var normalized = value.Normalize(NormalizationForm.FormKC);
        if (HasDisallowedUnicodeChars(normalized)
            || normalized.AsSpan().Count('/') != value.AsSpan().Count('/')
            || !IsSafeNormalizedStructure(normalized, allowTrailingSlash))
        {
            return true;
        }

        return HasEncodedPathTrick(value, allowTrailingSlash);
    }

    private static bool HasDisallowedUnicodeChars(string value)
    {
        if (value.AsSpan().IndexOfAny(LookalikePathChars) >= 0)
        {
            return true;
        }

        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeNormalizedStructure(string value, bool allowTrailingSlash)
    {
        if (value.Length == 0 || value[0] == '/' || value.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        var parts = value.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            if (segment is "." or "..")
            {
                return false;
            }

            if (segment.Length == 0)
            {
                if (!allowTrailingSlash || i < parts.Length - 1)
                {
                    return false;
                }

                continue;
            }

            if (segment.Trim().Length == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasEncodedPathTrick(string value, bool allowTrailingSlash)
    {
        if (!value.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i + 2 < value.Length; i++)
        {
            if (value[i] != '%' || !TryHexByte(value[i + 1], value[i + 2], out var b))
            {
                continue;
            }

            if (b is 0x2F or 0x5C or 0x2E or 0x25 or < 0x20 or 0x7F or 0xC0 or 0xC1)
            {
                return true;
            }

            if (b is 0xE0 or 0xF0
                && i + 5 < value.Length
                && value[i + 3] == '%'
                && TryHexByte(value[i + 4], value[i + 5], out var b2)
                && ((b == 0xE0 && b2 is >= 0x80 and <= 0x9F) || (b == 0xF0 && b2 is >= 0x80 and <= 0x8F)))
            {
                return true;
            }
        }

        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return true;
        }

        if (string.Equals(unescaped, value, StringComparison.Ordinal))
        {
            return false;
        }

        if (!unescaped.IsNormalized(NormalizationForm.FormC) || HasDisallowedUnicodeChars(unescaped))
        {
            return true;
        }

        var normalized = unescaped.Normalize(NormalizationForm.FormKC);
        return HasDisallowedUnicodeChars(normalized)
            || normalized.AsSpan().Count('/') != unescaped.AsSpan().Count('/')
            || !IsSafeNormalizedStructure(normalized, allowTrailingSlash);
    }

    private static bool TryHexByte(char high, char low, out int value)
    {
        var hi = HexNibble(high);
        var lo = HexNibble(low);
        if (hi < 0 || lo < 0)
        {
            value = 0;
            return false;
        }

        value = (hi << 4) | lo;
        return true;
    }

    private static int HexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    internal sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> memory) : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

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
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => memory.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
