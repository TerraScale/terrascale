using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Hosting.Files;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Uploads;

internal sealed record UploadPartError(int Status, string Code, string Message);

internal static class AppUploadMultipart
{
    private const int HeaderCountLimit = 16;
    private const int HeaderLengthLimit = 16 * 1024;
    private const int RandomKeyBytes = 16;

    public static async ValueTask<UploadPartError?> ReadAndStoreAsync(
        AppUploadBodyStream bodyStream,
        string boundary,
        AppUploadBinding binding,
        AppInvocation invocation,
        AppUploadTarget uploads,
        List<AppUploadedFile> stored,
        List<FileObjectRecord> storedRecords,
        Dictionary<string, string> fields,
        CancellationToken cancellationToken)
    {
        var reader = new MultipartReader(boundary, bodyStream)
        {
            HeadersCountLimit = HeaderCountLimit,
            HeadersLengthLimit = HeaderLengthLimit,
            BodyLengthLimit = RequestBodyLimits.UploadBytes(binding.MaxBytes),
        };

        var fieldCount = 0;
        var totalFieldBytes = 0;
        long totalFileBytes = 0;

        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !string.Equals(disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase))
                {
                    return new UploadPartError(StatusCodes.Status400BadRequest, "invalid_multipart", "Each multipart part must use form-data content disposition.");
                }

                var fieldName = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (!IsValidFieldName(fieldName))
                {
                    return new UploadPartError(StatusCodes.Status400BadRequest, "invalid_field", "Multipart field name is missing or invalid.");
                }

                var isFile = disposition.FileName.HasValue || disposition.FileNameStar.HasValue;
                if (!isFile)
                {
                    fieldCount++;
                    if (fieldCount > AppEdgeUploads.MaxFields)
                    {
                        return new UploadPartError(StatusCodes.Status400BadRequest, "too_many_fields", $"At most {AppEdgeUploads.MaxFields} form fields are allowed.");
                    }

                    var nameBytes = Encoding.UTF8.GetByteCount(fieldName!);
                    if (nameBytes > AppEdgeUploads.MaxFieldNameBytes || nameBytes > AppEdgeUploads.MaxTotalFieldBytes - totalFieldBytes)
                    {
                        return new UploadPartError(StatusCodes.Status400BadRequest, "field_too_large", "Form field exceeds the allowed size.");
                    }

                    totalFieldBytes += nameBytes;
                    var valueBudget = Math.Min(AppEdgeUploads.MaxFieldValueBytes, AppEdgeUploads.MaxTotalFieldBytes - totalFieldBytes);
                    var (value, valueBytes, overflow) = await ReadBoundedFieldAsync(section.Body, valueBudget, cancellationToken).ConfigureAwait(false);
                    if (overflow)
                    {
                        return new UploadPartError(StatusCodes.Status400BadRequest, "field_too_large", "Form field exceeds the allowed size.");
                    }

                    totalFieldBytes += valueBytes;
                    fields[fieldName!] = value;
                    continue;
                }

                var rawFileName = disposition.FileNameStar.HasValue
                    ? HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value
                    : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                var clientFileName = SanitizeFileName(rawFileName);
                var contentStream = section.Body;

                if (string.IsNullOrEmpty(rawFileName))
                {
                    var probe = new byte[1];
                    var read = await section.Body.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        continue;
                    }

                    contentStream = new PrefixedReadStream(probe, read, section.Body);
                }

                if (stored.Count >= AppEdgeUploads.MaxFiles)
                {
                    return new UploadPartError(StatusCodes.Status400BadRequest, "too_many_files", $"At most {AppEdgeUploads.MaxFiles} files are allowed.");
                }

                var remaining = binding.MaxBytes - totalFileBytes;
                if (remaining <= 0)
                {
                    return new UploadPartError(StatusCodes.Status413PayloadTooLarge, "upload_too_large", AppEdgeUploads.TooLargeMessage(binding.MaxBytes));
                }

                var key = GenerateKey(binding.Prefix);
                var outcome = await uploads.StoreAsync(
                    invocation,
                    binding.Bucket,
                    key,
                    contentStream,
                    section.ContentType,
                    remaining,
                    declaredLength: null,
                    conditions: default,
                    cancellationToken).ConfigureAwait(false);

                if (MapStreamFailure(bodyStream, binding.MaxBytes) is { } wireError)
                {
                    return wireError;
                }

                switch (outcome)
                {
                    case AppStoredUpload saved:
                        totalFileBytes += saved.SizeBytes;
                        stored.Add(new AppUploadedFile(
                            fieldName!,
                            clientFileName,
                            saved.Key,
                            binding.Bucket,
                            saved.SizeBytes,
                            saved.Sha256,
                            saved.ContentType));
                        storedRecords.Add(saved.Record);
                        break;

                    case HostFailure failure:
                        return MapHostFailure(failure, binding.MaxBytes);
                }
            }
        }
        catch (InvalidDataException ex)
        {
            if (MapStreamFailure(bodyStream, binding.MaxBytes) is { } failure)
            {
                return failure;
            }

            return ex.Message.Contains("body length limit", StringComparison.OrdinalIgnoreCase)
                ? new UploadPartError(StatusCodes.Status413PayloadTooLarge, "upload_too_large", AppEdgeUploads.TooLargeMessage(binding.MaxBytes))
                : new UploadPartError(StatusCodes.Status400BadRequest, "invalid_multipart", "The multipart upload payload is invalid or exceeds limits.");
        }
        catch (IOException)
        {
            return MapStreamFailure(bodyStream, binding.MaxBytes)
                ?? new UploadPartError(StatusCodes.Status499ClientClosedRequest, "client_disconnected", "Client disconnected before the upload completed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UploadPartError(StatusCodes.Status499ClientClosedRequest, "client_disconnected", "Client disconnected before the upload completed.");
        }

        return MapStreamFailure(bodyStream, binding.MaxBytes);
    }

    internal static async ValueTask DeleteStoredRecordsAsync(
        SystemStore system,
        BillingStore billing,
        FileCatalogStore catalog,
        FileObjectService files,
        PlatformEventBus events,
        TimeProvider time,
        ILogger logger,
        AppInvocation invocation,
        string bucketBinding,
        IReadOnlyList<string> guestKeys,
        IReadOnlyList<FileObjectRecord> records,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return;
        }

        var projectId = invocation.Key.ProjectId;
        try
        {
            var projectLookup = await system.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
            ProjectInfo? project = null;
            switch (projectLookup)
            {
                case ProjectInfo info:
                    project = info;
                    break;
                case SystemNotFound:
                case SystemStorageError:
                    break;
            }

            var deletedAny = false;
            var now = time.GetUtcNow();
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var guestKey = i < guestKeys.Count ? guestKeys[i] : string.Empty;
                var resolvedKey = AppUploadTarget.ResolveStorageKey(invocation, bucketBinding, guestKey);
                if (resolvedKey is null)
                {
                    AppEdgeUploads.LogCleanupKeyUnresolved(logger, projectId, invocation.Key.Name, bucketBinding);
                    continue;
                }

                if (!string.Equals(resolvedKey, record.Key, StringComparison.Ordinal)
                    || !string.Equals(projectId, record.ProjectId, StringComparison.Ordinal))
                {
                    AppEdgeUploads.LogCleanupKeyMismatch(logger, projectId, invocation.Key.Name, bucketBinding);
                    continue;
                }

                try
                {
                    var conditions = new ObjectWriteConditions(
                        new StringValues($"\"{record.Sha256}\""),
                        default,
                        null);
                    var deleted = await catalog.DeleteObjectAsync(
                        record.BucketId,
                        record.Key,
                        conditions,
                        cancellationToken).ConfigureAwait(false);
                    switch (deleted)
                    {
                        case DeletedObjectResult rec:
                            deletedAny = true;
                            events.Publish(new FileDeletedEvent(record.ProjectId, record.BucketName, rec.Key, now));
                            break;
                        case FileCatalogNotFound:
                        case FileCatalogPreconditionFailed:
                        case FileCatalogStorageError:
                            break;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    AppEdgeUploads.LogCleanupItemFailed(logger, ex, projectId);
                }
            }

            if (deletedAny)
            {
                if (project is not null)
                {
                    billing.InvalidateProjectStorageQuota(project.OwnerId, project.Id);
                }

                files.SignalDeleteJobs();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppEdgeUploads.LogCleanupFailed(logger, ex, projectId);
        }
    }

    internal static string GenerateKey(string prefix)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(RandomKeyBytes));
        if (string.IsNullOrEmpty(prefix))
        {
            return token;
        }

        return prefix[^1] == '/' ? prefix + token : prefix + "/" + token;
    }

    internal static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var slash = raw.LastIndexOfAny(['/', '\\']);
        var name = slash >= 0 ? raw[(slash + 1)..] : raw;
        var builder = new StringBuilder(Math.Min(name.Length, AppEdgeUploads.MaxFileNameLength));
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsControl(ch))
            {
                continue;
            }

            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1]))
                {
                    continue;
                }

                if (builder.Length + 2 > AppEdgeUploads.MaxFileNameLength)
                {
                    break;
                }

                builder.Append(ch);
                builder.Append(name[i + 1]);
                i++;
                continue;
            }

            if (char.IsLowSurrogate(ch))
            {
                continue;
            }

            if (builder.Length + 1 > AppEdgeUploads.MaxFileNameLength)
            {
                break;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static bool IsValidFieldName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static async ValueTask<(string Value, int Bytes, bool Overflow)> ReadBoundedFieldAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(maxBytes, 256));
        var scratch = new byte[Math.Min(1024, Math.Max(1, maxBytes + 1))];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(scratch, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (read > maxBytes - total)
            {
                return (string.Empty, total, true);
            }

            buffer.Write(scratch, 0, read);
            total += read;
        }

        return (total == 0 ? string.Empty : Encoding.UTF8.GetString(buffer.GetBuffer(), 0, total), total, false);
    }

    private static UploadPartError? MapStreamFailure(AppUploadBodyStream bodyStream, long maxBytes) =>
        bodyStream.Failure switch
        {
            UploadBodyFailure.None => null,
            UploadBodyFailure.TimedOut => new UploadPartError(StatusCodes.Status408RequestTimeout, "request_timeout", bodyStream.FailureMessage ?? "The request body was not received in time."),
            UploadBodyFailure.TooLarge => new UploadPartError(StatusCodes.Status413PayloadTooLarge, "upload_too_large", AppEdgeUploads.TooLargeMessage(maxBytes)),
            UploadBodyFailure.ClientDisconnected => new UploadPartError(StatusCodes.Status499ClientClosedRequest, "client_disconnected", bodyStream.FailureMessage ?? "Client disconnected before the upload completed."),
            _ => null,
        };

    private static UploadPartError MapHostFailure(HostFailure failure, long maxBytes) =>
        failure.Code switch
        {
            "limit_exceeded" => new UploadPartError(StatusCodes.Status413PayloadTooLarge, "upload_too_large", AppEdgeUploads.TooLargeMessage(maxBytes)),
            "quota_exceeded" => new UploadPartError(StatusCodes.Status402PaymentRequired, "plan_limit_exceeded", failure.Message),
            "unavailable" => new UploadPartError(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", failure.Message),
            "timeout" => new UploadPartError(StatusCodes.Status408RequestTimeout, "request_timeout", failure.Message),
            "not_found" => new UploadPartError(StatusCodes.Status404NotFound, "bucket_not_found", failure.Message),
            "forbidden" => new UploadPartError(StatusCodes.Status403Forbidden, "forbidden", failure.Message),
            "conflict" => new UploadPartError(StatusCodes.Status409Conflict, "conflict", failure.Message),
            "precondition_failed" => new UploadPartError(StatusCodes.Status412PreconditionFailed, "precondition_failed", failure.Message),
            "invalid_request" => new UploadPartError(StatusCodes.Status400BadRequest, "invalid_upload", failure.Message),
            _ => new UploadPartError(StatusCodes.Status500InternalServerError, "upload_failed", "The upload could not be completed."),
        };
}
