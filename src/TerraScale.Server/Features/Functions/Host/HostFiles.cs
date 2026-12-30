using TerraScale.Engine;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed partial class FunctionHost
{
    public const long MaxFileBytes = 4L * 1024 * 1024;

    private readonly union BucketResolution(FileBucketRecord, HostCallRefusal);

    private static HostCallResult Refused(BucketResolution resolution) => resolution switch
    {
        HostCallRefusal refusal => refusal.Answer,
        FileBucketRecord => HostAnswers.Unavailable("The server reached an unexpected state."),
    };

    private async ValueTask<BucketResolution> BucketAsync(JsonElement request, bool write, CancellationToken cancellationToken)
    {
        if (Text(request, "bucket") is not { } name || !Identifiers.IsValidName(name) || FileCatalogStore.IsInternalBucket(name))
        {
            return new HostCallRefusal(HostAnswers.Invalid("A bucket name is required."));
        }

        var scope = write ? "write" : "read";
        if (!(write ? context.CanWrite("bucket", name) : context.CanRead("bucket", name)))
        {
            return new HostCallRefusal(HostAnswers.Denied("bucket", $"{name}:{scope}", $"This function has no {scope} grant for the bucket {name}. An Admin can add it in the function settings."));
        }

        if (write && context.DryRun)
        {
            context.Discarded();
            return new HostCallRefusal(HostAnswers.Denied("bucket", "dry_run", "A dry run cannot change files; run the test without dry run to write files."));
        }

        return await services.Catalog.GetBucketByNameAsync(context.ProjectId, name, cancellationToken) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound => new HostCallRefusal(HostAnswers.Invalid($"The bucket {name} does not exist in this project.")),
            FileCatalogStorageError => new HostCallRefusal(HostAnswers.Unavailable("File storage could not answer right now.")),
        };
    }

    private static bool Key(JsonElement request, out string key)
    {
        key = Text(request, "key") ?? string.Empty;
        return ObjectKeys.Validate(key) switch
        {
            ValidObjectKey => true,
            InvalidObjectKey => false,
        };
    }

    private async ValueTask<HostCallResult> FileGetAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await BucketAsync(request, false, cancellationToken);
        if (resolved is not FileBucketRecord bucket)
        {
            return Refused(resolved);
        }

        if (!Key(request, out var key))
        {
            return HostAnswers.Invalid("files.get needs a valid key.");
        }

        var watch = Stopwatch.StartNew();
        var found = await services.Catalog.GetObjectByNameAsync(context.ProjectId, bucket.Name, key, cancellationToken);
        if (found is not FileObjectRecord record)
        {
            return found switch
            {
                FileCatalogNotFound => HostAnswers.NotFound(),
                FileCatalogStorageError => HostAnswers.Unavailable("File storage could not answer right now."),
                FileObjectRecord => HostAnswers.Unavailable("File storage could not answer right now."),
            };
        }

        if (record.SizeBytes > MaxFileBytes)
        {
            return HostAnswers.Invalid($"The file is {record.SizeBytes} bytes; a function can read files of at most {MaxFileBytes} bytes.");
        }

        var bytes = await ReadFileAsync(record, fetch: true, cancellationToken);
        if (bytes is null)
        {
            return HostAnswers.Unavailable("The file's bytes could not be read right now.");
        }

        services.Metrics.Record(context.ProjectId, null, EndpointGroups.Files, EndpointGroups.Files, services.Server.Region, 200, (long)watch.Elapsed.TotalMicroseconds, 0, bytes.Length, 0, 0, 1, context.OwnerId);
        context.Read(1);
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "value");
            writer.WriteStartObject("value");
            writer.WriteString("key", record.Key);
            writer.WriteString("contentType", record.ContentType);
            writer.WriteNumber("size", record.SizeBytes);
            writer.WriteString("base64", Convert.ToBase64String(bytes));
            writer.WriteEndObject();
        });
    }

    private async ValueTask<byte[]?> ReadFileAsync(FileObjectRecord record, bool fetch, CancellationToken cancellationToken)
    {
        switch (await services.Files.OpenReadStreamAsync(record, null, cancellationToken))
        {
            case FileDownloadStream download:
                await using (download)
                {
                    var bytes = new byte[record.SizeBytes];
                    var read = await download.Content.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken);
                    return read == bytes.Length ? bytes : null;
                }

            case FileBlobNotFound when fetch:
                return await services.BlobSync.FetchForReadAsync(record, cancellationToken) switch
                {
                    BlobFetched => await ReadFileAsync(record, fetch: false, cancellationToken),
                    BlobFetchPending => null,
                    BlobFetchFailed => null,
                };
            case FileBlobNotFound:
            case FileBlobRangeNotSatisfiable:
            case FileBlobInvalidKey:
            case FileBlobIoFailure:
                return null;
        }

        return null;
    }

    private async ValueTask<HostCallResult> FilePutAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await BucketAsync(request, true, cancellationToken);
        if (resolved is not FileBucketRecord bucket)
        {
            return Refused(resolved);
        }

        if (!Key(request, out var key))
        {
            return HostAnswers.Invalid("files.put needs a valid key.");
        }

        byte[] bytes;
        try
        {
            bytes = Text(request, "base64") is { } base64
                ? Convert.FromBase64String(base64)
                : Encoding.UTF8.GetBytes(Text(request, "text") ?? string.Empty);
        }
        catch (FormatException)
        {
            return HostAnswers.Invalid("files.put base64 is not valid base64.");
        }

        if (bytes.Length > MaxFileBytes)
        {
            return HostAnswers.Invalid($"A function can write files of at most {MaxFileBytes} bytes.");
        }

        var contentType = ObjectContentTypes.Normalize(Text(request, "contentType"));
        var prior = await services.Catalog.GetObjectByNameAsync(context.ProjectId, bucket.Name, key, cancellationToken) is FileObjectRecord existing ? existing.SizeBytes : 0L;
        var watch = Stopwatch.StartNew();
        var reserved = await services.Billing.ReserveUploadStorageAsync(context.OwnerId, context.ProjectId, bytes.Length, bytes.Length, QuotaReservingStream.SliceBytes, prior, cancellationToken);
        if (reserved is not UploadStorageReservation granted)
        {
            return reserved switch
            {
                PlanLimitExceeded => HostAnswers.Denied("bucket", "plan_limit_exceeded", "The project's file storage is full for its plan."),
                BillingStorageError => HostAnswers.Unavailable("File storage quota could not be checked right now."),
                UploadStorageReservation => HostAnswers.Unavailable("File storage quota could not be checked right now."),
            };
        }

        using var reservation = granted.Reservation;
        using var body = new MemoryStream(bytes, writable: false);
        var uploaded = await services.Files.UploadStreamAsync(
            context.ProjectId, bucket, key, body, contentType, bytes.Length, Math.Min(bytes.Length, reservation.Bytes),
            new ObjectWriteConditions(default, default, null), reservation.ReplacementBytes, cancellationToken);
        switch (uploaded)
        {
            case FileObjectRecord record:
                services.Metrics.Record(context.ProjectId, null, EndpointGroups.Files, EndpointGroups.Files, services.Server.Region, 200, (long)watch.Elapsed.TotalMicroseconds, bytes.Length, 0, 0, 1, 1, context.OwnerId);
                context.Wrote(1);
                services.Events.Publish(new FileUploadedEvent(context.ProjectId, bucket.Name, record.Key, record.SizeBytes, services.Time.GetUtcNow()));
                return HostAnswers.Write(writer =>
                {
                    writer.WriteString("kind", "ok");
                    writer.WriteStartObject("value");
                    writer.WriteString("key", record.Key);
                    writer.WriteNumber("size", record.SizeBytes);
                    writer.WriteString("sha256", record.Sha256);
                    writer.WriteEndObject();
                });
            case FileBlobTooLarge:
                return HostAnswers.Denied("bucket", "plan_limit_exceeded", "The project's file storage is full for its plan.");
            case FileCatalogConflict:
            case FileBlobPreconditionFailed:
                return HostAnswers.Conflict("The file changed while it was written.");
            case FileBlobInvalidKey invalid:
                return HostAnswers.Invalid(invalid.Message);
            case FileBlobNotFound:
                return HostAnswers.Invalid($"The bucket {bucket.Name} no longer exists.");
            case FileBlobIoFailure:
                return HostAnswers.Unavailable("File storage could not store the file right now.");
        }

        return HostAnswers.Unavailable("File storage did not answer.");
    }

    private async ValueTask<HostCallResult> FileDeleteAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await BucketAsync(request, true, cancellationToken);
        if (resolved is not FileBucketRecord bucket)
        {
            return Refused(resolved);
        }

        if (!Key(request, out var key))
        {
            return HostAnswers.Invalid("files.delete needs a valid key.");
        }

        var deleted = await services.Catalog.DeleteObjectAsync(bucket.Id, key, new ObjectWriteConditions(default, default, null), cancellationToken);
        switch (deleted)
        {
            case DeletedObjectResult:
                services.Files.SignalJobs();
                context.Wrote(1);
                services.Events.Publish(new FileDeletedEvent(context.ProjectId, bucket.Name, key, services.Time.GetUtcNow()));
                return HostAnswers.Ok();
            case FileCatalogNotFound:
                return HostAnswers.NotFound();
            case FileCatalogPreconditionFailed:
                return HostAnswers.Conflict("The file changed while it was deleted.");
            case FileCatalogStorageError:
                return HostAnswers.Unavailable("File storage could not delete the file right now.");
        }

        return HostAnswers.Unavailable("File storage did not answer.");
    }

    private async ValueTask<HostCallResult> FileListAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await BucketAsync(request, false, cancellationToken);
        if (resolved is not FileBucketRecord bucket)
        {
            return Refused(resolved);
        }

        var prefix = Text(request, "prefix");
        var limit = Math.Clamp(Number(request, "limit") ?? 100, 1, CursorPagination.MaxLimit);
        var listed = await services.Catalog.ListObjectsAsync(bucket.Id, prefix, null, limit, Text(request, "cursor"), cancellationToken);
        if (listed is not FileObjectListPage page)
        {
            return HostAnswers.Unavailable("File storage could not list files right now.");
        }

        context.Read(Math.Max(1, page.Items.Count));
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "value");
            writer.WriteStartObject("value");
            writer.WriteStartArray("items");
            foreach (var item in page.Items)
            {
                writer.WriteStartObject();
                writer.WriteString("key", item.Key);
                writer.WriteNumber("size", item.SizeBytes);
                writer.WriteString("contentType", item.ContentType);
                writer.WriteString("updatedAt", item.UpdatedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (page.NextCursor is { } next)
            {
                writer.WriteString("nextCursor", next);
            }

            writer.WriteEndObject();
        });
    }

    private async ValueTask<HostCallResult> FileSignedUrlAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await BucketAsync(request, false, cancellationToken);
        if (resolved is not FileBucketRecord bucket)
        {
            return Refused(resolved);
        }

        if (!Key(request, out var key))
        {
            return HostAnswers.Invalid("files.signedUrl needs a valid key.");
        }

        var seconds = SignedFileUrls.DefaultExpiresSeconds;
        if (request.TryGetProperty("expiresInSeconds", out var rawExpires) && rawExpires.ValueKind != JsonValueKind.Null)
        {
            if (rawExpires.ValueKind != JsonValueKind.Number || !rawExpires.TryGetInt32(out seconds) || seconds < 1 || seconds > SignedFileUrls.MaxExpiresSeconds)
            {
                return HostAnswers.Invalid($"expiresInSeconds must be between 1 and {SignedFileUrls.MaxExpiresSeconds}.");
            }
        }

        var inline = false;
        if (Text(request, "disposition") is { } disposition)
        {
            if (disposition is not ("attachment" or "inline"))
            {
                return HostAnswers.Invalid("disposition must be attachment or inline.");
            }

            inline = disposition == "inline";
        }

        if (string.IsNullOrWhiteSpace(services.Server.PublicUrl))
        {
            return HostAnswers.Unavailable("Signed file URLs need TS_PUBLIC_URL on this server.");
        }

        var found = await services.Catalog.GetObjectByNameAsync(context.ProjectId, bucket.Name, key, cancellationToken);
        if (found is not FileObjectRecord)
        {
            return found switch
            {
                FileCatalogNotFound => HostAnswers.NotFound(),
                FileCatalogStorageError => HostAnswers.Unavailable("File storage could not answer right now."),
                FileObjectRecord => HostAnswers.Unavailable("File storage could not answer right now."),
            };
        }

        var link = services.SignedFiles.Mint(context.ProjectId, context.OwnerId, bucket, key, TimeSpan.FromSeconds(seconds), inline);
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "value");
            writer.WriteStartObject("value");
            writer.WriteString("url", link.Url);
            writer.WriteString("expiresAt", link.ExpiresAt);
            writer.WriteString("bucket", bucket.Name);
            writer.WriteString("key", key);
            writer.WriteEndObject();
        });
    }
}
