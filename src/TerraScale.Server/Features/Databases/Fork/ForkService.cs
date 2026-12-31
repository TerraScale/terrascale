using System.Security.Cryptography;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal sealed record ForkRefused(int Status, string Code, string Message, string? RunningFork = null);
internal readonly union ForkStartResult(DatabaseInfo, ForkRefused);

internal sealed class ForkService(SystemStore store, DocumentEngine engine, BillingStore billing, FleetKeyAccess fleet,
    ForkWorker worker, AuditStore audit, TimeProvider time)
{
    private const long MaximumDocuments = 2_000_000;

    internal async ValueTask<ForkStartResult> StartAsync(HttpContext context, AuthorizedDatabase source, ForkDatabaseRequest request,
        string? previewOwner, CancellationToken ct)
    {
        if (source.Database.Tenant is not null || source.Database.IsUserPool || source.Database.IsPlatform)
        {
            return new ForkRefused(400, "unsupported_source", "Choose a project database. Tenant and internal databases cannot be copied.");
        }
        if (!DatabaseReadiness.IsReady(source.Database))
        {
            return new ForkRefused(409, DatabaseReadiness.Code, DatabaseReadiness.Message);
        }
        if (previewOwner is not null && (previewOwner.Length is 0 or > 128 || previewOwner.Any(char.IsControl)
            || previewOwner.IndexOf('/') <= 0 || previewOwner.EndsWith('/')))
        {
            return new ForkRefused(400, "validation_error", "Choose a valid preview owner.");
        }
        if (fleet.Level < KeyAccessLevels.DatabaseForks)
        {
            return new ForkRefused(503, "upgrade_in_progress", "Wait for all servers to finish upgrading and try again.");
        }
        if (request.Data is not ("copy" or "empty") || request.Label is { Length: > 64 } || request.Label?.Any(char.IsControl) == true)
        {
            return new ForkRefused(400, "validation_error", "Choose copy or empty and use a label of up to 64 characters.");
        }

        if (source.Database.ProjectId != source.Project.Id
            || !string.Equals(source.EngineKey, SystemStore.ResolveEngineKey(source.Project.Id, source.Database.Name), StringComparison.Ordinal))
        {
            return new ForkRefused(403, "invalid_source", "Choose a database from this project.");
        }

        using var admission = previewOwner is null ? null : await worker.WaitForPreviewAsync(ct);
        var project = source.Project;
        using var gate = await billing.AcquireOwnerQuotaGateAsync(project.OwnerId, ct);
        switch (await store.RunningForkAsync(project.Id, previewOwner, ct))
        {
            case DatabaseInfo running:
                return new ForkRefused(409, "fork_in_progress", $"Check the status of {running.Name}.", running.Name);
            case SystemStorageError error:
                return new ForkRefused(500, "storage_error", error.Message);
            case SystemNotFound:
                break;
        }

        switch (await billing.CheckDatabaseQuotaAsync(project.OwnerId, project.Id, ct))
        {
            case PlanLimitExceeded exceeded:
                return new ForkRefused(402, "plan_limit_exceeded", PlanQuotaHttp.LimitError(exceeded).Message);
            case BillingStorageError error:
                return new ForkRefused(500, "storage_error", error.Message);
            case QuotaAvailable:
                break;
        }

        if (await engine.ListCollectionsAsync(source.EngineKey, ct) is not IReadOnlyList<CollectionDefinition> collections
            || await engine.GetDatabaseStorageInfoAsync(source.EngineKey, ct) is not DatabaseStorageInfo { LocalBytes: > 0 } info)
        {
            return new ForkRefused(500, "storage_error", "Could not measure the source database.");
        }

        long documents = 0;
        if (request.Data == "copy")
        {
            if (await engine.CountForkDocumentsAsync(source.EngineKey, collections, ct) is not long count)
            {
                return new ForkRefused(500, "storage_error", "Could not count the source documents. Try again.");
            }
            documents = count;
            if (documents > MaximumDocuments)
            {
                return new ForkRefused(413, "fork_too_large",
                    $"This database has {documents} documents. The copy limit is {MaximumDocuments}. Choose empty to copy just the schema.");
            }
        }

        var reserved = await billing.ReserveStorageAsync(project.OwnerId, project.Id, Math.Max(info.LocalBytes, 65536), 0, ct);
        return reserved switch
        {
            PlanLimitExceeded exceeded => new ForkRefused(402, "plan_limit_exceeded", PlanQuotaHttp.LimitError(exceeded).Message),
            BillingStorageError error => new ForkRefused(500, "storage_error", error.Message),
            StorageReservation reservation => await CreateAsync(context, source, request, previewOwner, documents, reservation, admission, ct),
        };
    }

    private async ValueTask<ForkStartResult> CreateAsync(HttpContext context, AuthorizedDatabase source, ForkDatabaseRequest request, string? previewOwner, long documents, StorageReservation reservation, ForkWorker.Admission? admission, CancellationToken ct)
    {
        var scheduled = false;
        try
        {
            var name = "fork_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz234567", 26);
            var fork = new DatabaseFork(source.Database.Name, request.Label, "copying", 0, time.GetUtcNow(), DocumentsTotal: documents) { PreviewOwner = previewOwner };
            var created = await store.CreateDatabaseAsync(source.Project.Id, name, source.Database.Regions, true, ct, fork: fork);
            return created switch
            {
                SystemConflict conflict => new ForkRefused(409, conflict.Code, conflict.Message),
                SystemValidation invalid => new ForkRefused(400, "validation_error", invalid.Message),
                SystemStorageError error => new ForkRefused(500, "storage_error", error.Message),
                DatabaseInfo destination => await ScheduleAsync(destination),
            };

            async ValueTask<ForkStartResult> ScheduleAsync(DatabaseInfo destination)
            {
                scheduled = worker.Schedule(new ForkJob(source.Database, destination, request.Data == "copy", reservation), admission);
                if (!scheduled)
                {
                    await store.ChangeForkAsync(destination, fork with { State = "failed", Error = "Server busy. Try again shortly." }, 0, ct);
                    return new ForkRefused(503, "fork_busy", "Try again shortly.");
                }

                return await audit.RecordedAsync(context, destination,
                    source.Project.Id, "database.fork", AuditTargets.Database, destination.Name,
                    AuditStore.Details(("source", source.Database.Id), ("data", request.Data)));
            }
        }
        finally
        {
            if (!scheduled)
            {
                reservation.Dispose();
            }
        }
    }
}
