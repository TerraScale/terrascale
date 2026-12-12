using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed class ProjectAppFiles(
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    ReplicatedBlobSync blobSync)
{
    private const string BucketName = "hosted_apps";

    private sealed record Attachment(FileObjectRecord Record, AppFileEntry Entry);
    private readonly union AttachmentResult(Attachment, HostingError);
    private readonly union BucketResult(FileBucketRecord, HostingError);

    internal AppFiles Bind() => new(ListAsync, ReadAsync, UploadAsync, DeleteAsync, PurgeAsync);

    private static string Prefix(AppKey app) => $"applications/{app.Name}/";

    private static string Prefix(AppFileScope scope) => $"{Prefix(scope.App)}{scope.UserId}/{scope.Folder}/";

    private static bool ValidScope(AppFileScope scope) =>
        scope?.App is not null && Identifiers.IsValidDocumentId(scope.App.ProjectId) && AppFiles.IsValid(scope);

    private static bool ValidKey(string key) => ObjectKeys.Validate(key) switch
    {
        ValidObjectKey => true,
        InvalidObjectKey => false,
    };

    private static HostingError InvalidFile() => HostingError.Invalid("Invalid application file.");

    private async ValueTask<bool> ReadyAsync(CancellationToken ct)
    {
        if (catalog.FileRoutesOpenLatched)
        {
            return true;
        }

        var peers = discovery.GetPeers();
        var contacts = new FilePeerContact[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            contacts[i] = new FilePeerContact(peers[i].Node, discovery.FirstContactAt(peers[i].Node));
        }

        return await catalog.ReadinessAsync(contacts, ct) switch
        {
            FileRoutesOpen => true,
            FileRoutesImporting => false,
            FileRoutesSyncing => false,
        };
    }

    private async ValueTask<AppFileListResult> ListAsync(AppFileScope scope, CancellationToken ct)
    {
        if (!ValidScope(scope))
        {
            return InvalidFile();
        }

        var entries = new List<AppFileEntry>();
        return await VisitAsync(scope.App, Prefix(scope), Collect, ct) switch
        {
            HostingSuccess => new AppFileList(entries),
            HostingError error => error,
        };

        ValueTask<HostingResult> Collect(Attachment file)
        {
            if (entries.Count >= AppFiles.MaxFiles || entries.Count > 0 && entries[^1].Id == file.Entry.Id)
            {
                return ValueTask.FromResult<HostingResult>(HostingError.Conflict());
            }

            entries.Add(file.Entry);
            return ValueTask.FromResult<HostingResult>(new HostingSuccess());
        }
    }

    private async ValueTask<AttachmentResult> FindAsync(AppFileScope scope, string id, CancellationToken ct)
    {
        if (!ValidScope(scope) || !AppFiles.IsId(id))
        {
            return InvalidFile();
        }

        Attachment? match = null;
        return await VisitAsync(scope.App, $"{Prefix(scope)}{id}/", Select, ct) switch
        {
            HostingSuccess when match is not null => match,
            HostingSuccess => HostingError.Missing(),
            HostingError error => error,
        };

        ValueTask<HostingResult> Select(Attachment file)
        {
            if (match is not null)
            {
                return ValueTask.FromResult<HostingResult>(HostingError.Conflict());
            }

            match = file;
            return ValueTask.FromResult<HostingResult>(new HostingSuccess());
        }
    }

    private async ValueTask<HostingResult> VisitAsync(
        AppKey app, string prefix, Func<Attachment, ValueTask<HostingResult>> visit, CancellationToken ct)
    {
        if (!await ReadyAsync(ct))
        {
            return HostingError.Storage();
        }

        return await catalog.GetBucketByNameAsync(app.ProjectId, BucketName, ct) switch
        {
            FileBucketRecord bucket => await VisitObjectsAsync(bucket, app, prefix, visit, ct),
            FileCatalogNotFound => new HostingSuccess(),
            FileCatalogStorageError => HostingError.Storage(),
        };
    }

    private async ValueTask<HostingResult> VisitObjectsAsync(
        FileBucketRecord bucket, AppKey app, string prefix, Func<Attachment, ValueTask<HostingResult>> visit, CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var page = await catalog.ListObjectsAsync(bucket.Id, prefix, null, AppFiles.MaxFiles, cursor, ct) switch
            {
                FileObjectListPage found => found,
                FileCatalogStorageError => null,
            };
            if (page is null)
            {
                return HostingError.Storage();
            }

            foreach (var item in page.Items)
            {
                if (ParseAttachment(item, bucket.Id, app, prefix) is not { } file)
                {
                    continue;
                }

                var error = await visit(file) switch
                {
                    HostingSuccess => null,
                    HostingError failure => failure,
                };
                if (error is not null)
                {
                    return error;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return new HostingSuccess();
    }

    private static Attachment? ParseAttachment(FileObjectRecord item, string bucketId, AppKey app, string prefix)
    {
        if (item.ProjectId != app.ProjectId || item.BucketId != bucketId || item.BucketName != BucketName
            || item.SizeBytes is <= 0 or > AppFiles.MaxBytes
            || !item.Key.StartsWith(prefix, StringComparison.Ordinal) || !ValidKey(item.Key)
            || item.Key.Split('/') is not ["applications", var name, var userId, var folder, var id, var filename]
            || name != app.Name || !AppFiles.IsValid(new AppFileScope(app, userId, folder))
            || !AppFiles.IsId(id) || !AppFiles.IsName(filename))
        {
            return null;
        }

        return new Attachment(item, new AppFileEntry(id, filename, item.SizeBytes));
    }

    private async ValueTask<AppFileReadResult> ReadAsync(AppFileScope scope, string id, CancellationToken ct) =>
        await FindAsync(scope, id, ct) switch
        {
            Attachment file => await OpenAsync(file, true, ct),
            HostingError error => error,
        };

    private async ValueTask<AppFileReadResult> OpenAsync(Attachment file, bool fetch, CancellationToken ct) =>
        await files.OpenReadStreamAsync(file.Record, null, ct) switch
        {
            FileDownloadStream stream => await ReadBodyAsync(file.Entry, stream, ct),
            FileBlobNotFound when fetch => await blobSync.FetchForReadAsync(file.Record, ct) switch
            {
                BlobFetched => await OpenAsync(file, false, ct),
                BlobFetchPending => HostingError.Storage(),
                BlobFetchFailed => HostingError.Storage(),
            },
            FileBlobNotFound => HostingError.Storage(),
            FileBlobRangeNotSatisfiable => HostingError.Storage(),
            FileBlobInvalidKey => HostingError.Storage(),
            FileBlobIoFailure => HostingError.Storage(),
        };

    private static async ValueTask<AppFileReadResult> ReadBodyAsync(AppFileEntry entry, FileDownloadStream download, CancellationToken ct)
    {
        try
        {
            await using var stream = download;
            if (stream.ContentLength != entry.Bytes || stream.TotalLength != entry.Bytes || stream.IsPartial)
            {
                return HostingError.Storage();
            }

            var bytes = new byte[(int)entry.Bytes];
            var content = stream.Content;
            if (await content.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct) != bytes.Length
                || await content.ReadAsync(new byte[1], ct) != 0)
            {
                return HostingError.Storage();
            }

            return new AppFileBody(entry.Name, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return HostingError.Storage();
        }
    }

    private async ValueTask<HostingResult> UploadAsync(AppFileScope scope, string id, string name, byte[] bytes, CancellationToken ct)
    {
        if (!ValidScope(scope) || !AppFiles.IsId(id) || !AppFiles.IsName(name) || bytes is not { Length: > 0 and <= AppFiles.MaxBytes })
        {
            return InvalidFile();
        }

        var key = $"{Prefix(scope)}{id}/{name}";
        if (!ValidKey(key))
        {
            return InvalidFile();
        }

        if (!await ReadyAsync(ct))
        {
            return HostingError.Storage();
        }

        return await UploadBucketAsync(scope.App.ProjectId, ct) switch
        {
            FileBucketRecord bucket => await WriteAsync(bucket, key, bytes, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<BucketResult> UploadBucketAsync(string projectId, CancellationToken ct) =>
        await catalog.GetBucketByNameAsync(projectId, BucketName, ct) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound => await system.GetProjectAsync(projectId, ct) switch
            {
                ProjectInfo project => await EnsureBucketAsync(project, ct),
                SystemNotFound => HostingError.Missing(),
                SystemStorageError => HostingError.Storage(),
            },
            FileCatalogStorageError => HostingError.Storage(),
        };

    private async ValueTask<BucketResult> EnsureBucketAsync(ProjectInfo project, CancellationToken ct)
    {
        using var gate = await billing.AcquireOwnerQuotaGateAsync(project.OwnerId, ct);
        return await catalog.GetBucketByNameAsync(project.Id, BucketName, ct) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound => await billing.CheckBucketQuotaAsync(project.OwnerId, project.Id, ct) switch
            {
                QuotaAvailable => await CreateBucketAsync(project.Id, ct),
                PlanLimitExceeded => new HostingError(402, "plan_limit_exceeded", "Project bucket limit reached."),
                BillingStorageError => HostingError.Storage(),
            },
            FileCatalogStorageError => HostingError.Storage(),
        };
    }

    private async ValueTask<BucketResult> CreateBucketAsync(string projectId, CancellationToken ct) =>
        await catalog.CreateBucketAsync(projectId, BucketName, ct) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogConflict => await catalog.GetBucketByNameAsync(projectId, BucketName, ct) switch
            {
                FileBucketRecord existing => existing,
                FileCatalogNotFound => HostingError.Conflict(),
                FileCatalogStorageError => HostingError.Storage(),
            },
            FileCatalogValidation => HostingError.Storage(),
            FileCatalogStorageError => HostingError.Storage(),
        };

    private async ValueTask<HostingResult> WriteAsync(FileBucketRecord bucket, string key, byte[] bytes, CancellationToken ct)
    {
        using var body = new MemoryStream(bytes, writable: false);
        return await files.UploadStreamAsync(
            bucket.ProjectId, bucket, key, body, "application/octet-stream", bytes.Length, AppFiles.MaxBytes, new ObjectWriteConditions(default, "*", null), 0L, ct) switch
        {
            FileObjectRecord => new HostingSuccess(),
            FileBlobTooLarge => InvalidFile(),
            FileCatalogConflict => HostingError.Conflict(),
            FileBlobPreconditionFailed => HostingError.Conflict(),
            FileBlobInvalidKey => InvalidFile(),
            FileBlobNotFound => HostingError.Missing(),
            FileBlobIoFailure => HostingError.Storage(),
        };
    }

    private async ValueTask<HostingResult> DeleteAsync(AppFileScope scope, string id, CancellationToken ct) =>
        await FindAsync(scope, id, ct) switch
        {
            Attachment file => await RemoveAsync(file, false, ct),
            HostingError error => error,
        };

    private ValueTask<HostingResult> PurgeAsync(AppKey app, CancellationToken ct) =>
        app is not null && Identifiers.IsValidDocumentId(app.ProjectId) && AppOrigins.IsValidName(app.Name)
            ? VisitAsync(app, Prefix(app), file => RemoveAsync(file, true, ct), ct)
            : ValueTask.FromResult<HostingResult>(InvalidFile());

    private async ValueTask<HostingResult> RemoveAsync(Attachment file, bool purge, CancellationToken ct)
    {
        var result = await catalog.DeleteObjectAsync(file.Record.BucketId, file.Record.Key, new ObjectWriteConditions(default, default, null), ct);
        return result switch
        {
            DeletedObjectResult => Deleted(),
            FileCatalogPreconditionFailed => HostingError.Conflict(),
            FileCatalogNotFound when purge => new HostingSuccess(),
            FileCatalogNotFound => HostingError.Missing(),
            FileCatalogStorageError => HostingError.Storage(),
        };
    }

    private HostingSuccess Deleted()
    {
        files.SignalJobs();
        return new HostingSuccess();
    }
}
