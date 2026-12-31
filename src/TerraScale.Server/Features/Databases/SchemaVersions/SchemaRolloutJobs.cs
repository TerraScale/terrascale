using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public readonly record struct SchemaJobStepDone;

public readonly record struct SchemaJobStepIdle;

public readonly record struct SchemaJobStepDeferred(string Reason);

public readonly union SchemaJobStepOutcome(SchemaJobStepDone, SchemaJobStepIdle, SchemaJobStepDeferred);

public sealed class SchemaRolloutJobs(
    SchemaRolloutJobStore jobs,
    SchemaTemplateStore templates,
    RegionalSchemaRunner rollouts,
    PeerDiscovery peers,
    TenantAuthorityClient client,
    ServerConfig config,
    SystemStore systemStore,
    TenantAuthority authority)
{
    public const int PageSize = SchemaRolloutService.MaxBatch;
    public const int MaxNameLength = 64;

    private const int OpenScan = 100;
    private const int ControlScan = 50;

    public bool HostsRunner => authority.Resolve() is TenantAuthorityLocal;

    public async ValueTask<CreateSchemaRolloutJobOutcome> CreateAsync(string projectId, SchemaRolloutJobRequest? request, CancellationToken cancellationToken)
    {
        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        if (Unhosted() is { } unhosted)
        {
            return unhosted;
        }

        var selector = Normalize(request!);
        var loaded = await templates.GetAsync(projectId, selector.Template, selector.Version, cancellationToken);
        if (loaded is not StoredSchemaTemplate)
        {
            return loaded switch
            {
                SchemaTemplateMissing missing => missing,
                SchemaVersionStorageFailure failure => failure,
                StoredSchemaTemplate => new SchemaVersionStorageFailure("The template could not be read."),
            };
        }

        var open = await jobs.FindOpenAsync(projectId, OpenScan, cancellationToken);
        return open switch
        {
            IReadOnlyList<StoredSchemaRolloutJob> existing when existing.FirstOrDefault(job => job.Selector == selector) is { } same => same,
            IReadOnlyList<StoredSchemaRolloutJob> => await jobs.SaveJobAsync(jobs.NewJob(projectId, selector), cancellationToken) switch
            {
                StoredSchemaRolloutJob saved => saved,
                SchemaVersionStorageFailure failure => failure,
            },
            SchemaVersionStorageFailure failure => failure,
        };
    }

    public async ValueTask<ControlSchemaRolloutJobOutcome> ControlAsync(string projectId, string id, string action, CancellationToken cancellationToken)
    {
        if (!SchemaRolloutJobActions.IsKnown(action))
        {
            return new SchemaTemplateInvalid("action must be pause, resume or retry.");
        }

        if (Unhosted() is { } unhosted)
        {
            return unhosted;
        }

        var found = await jobs.GetJobAsync(projectId, id, cancellationToken);
        if (found is not StoredSchemaRolloutJob job)
        {
            return found switch
            {
                SchemaRolloutJobMissing missing => missing,
                SchemaVersionStorageFailure failure => failure,
                StoredSchemaRolloutJob => new SchemaRolloutJobMissing(id),
            };
        }

        if (Transition(job, action) is not { } next)
        {
            return new SchemaRolloutJobRejected(RejectMessage(job, action));
        }

        var seq = job.ControlSeq + 1;
        var saved = await jobs.SaveControlAsync(new SchemaRolloutJobControl(job.Id, projectId, action, seq), cancellationToken);
        return saved switch
        {
            SchemaJobSaved => next with { Message = "Requested. The runner applies this within a few seconds." },
            SchemaVersionStorageFailure failure => failure,
        };
    }

    public async ValueTask<SchemaJobStepOutcome> StepAsync(CancellationToken cancellationToken)
    {
        if (!HostsRunner)
        {
            return new SchemaJobStepIdle();
        }

        if (await ApplyControlsAsync(cancellationToken) is { } controlFailure)
        {
            return new SchemaJobStepDeferred(controlFailure.Message);
        }

        var active = await jobs.FindActiveAsync(1, cancellationToken);
        return active switch
        {
            IReadOnlyList<StoredSchemaRolloutJob> { Count: > 0 } found => await RunPageAsync(found[0], cancellationToken),
            IReadOnlyList<StoredSchemaRolloutJob> => new SchemaJobStepIdle(),
            SchemaVersionStorageFailure failure => new SchemaJobStepDeferred(failure.Message),
        };
    }

    private SchemaRolloutJobUnhosted? Unhosted() =>
        authority.Resolve() switch
        {
            TenancyAuthorityUnavailable unavailable => new SchemaRolloutJobUnhosted(unavailable.Code, unavailable.Message, unavailable.Retryable),
            TenantAuthorityLocal => null,
            TenantAuthorityRemote => null,
        };

    private static SchemaTemplateInvalid? Validate(SchemaRolloutJobRequest? request)
    {
        if (request is null)
        {
            return new SchemaTemplateInvalid("A rollout job requires a valid template name and version.");
        }

        if (!Identifiers.IsValidName(request.Template) || request.Version is < 1 or > SchemaTemplateValidator.MaxVersion)
        {
            return new SchemaTemplateInvalid("A rollout job requires a valid template name and version.");
        }

        if (request.FromVersion is { } from && (from < 1 || from > request.Version))
        {
            return new SchemaTemplateInvalid("fromVersion must be between 1 and the target version. Downgrades are not supported.");
        }

        if (request.Name is { Length: > SchemaRolloutService.MaxDatabaseNameLength })
        {
            return new SchemaTemplateInvalid($"name is a database name prefix of at most {SchemaRolloutService.MaxDatabaseNameLength} characters.");
        }

        return InvalidScope(request.Environment, "environment") ?? InvalidScope(request.Service, "service");
    }

    private static SchemaTemplateInvalid? InvalidScope(string? value, string field) =>
        value is null or { Length: 0 } || (value.Length <= MaxNameLength && Identifiers.IsValidName(value))
            ? null
            : new SchemaTemplateInvalid($"{field} must be a valid name of at most {MaxNameLength} characters.");

    private static SchemaRolloutJobRequest Normalize(SchemaRolloutJobRequest request) =>
        request with
        {
            Environment = request.Environment is { Length: > 0 } environment ? environment : null,
            Service = request.Service is { Length: > 0 } service ? service : null,
            Name = request.Name is { Length: > 0 } name ? name : null,
        };

    private static StoredSchemaRolloutJob? Transition(StoredSchemaRolloutJob job, string action) =>
        action switch
        {
            SchemaRolloutJobActions.Pause when SchemaRolloutJobStates.IsActive(job.State) => job with { State = SchemaRolloutJobStates.Paused },
            SchemaRolloutJobActions.Resume when job.State == SchemaRolloutJobStates.Paused => job with { State = SchemaRolloutJobStates.Queued },
            SchemaRolloutJobActions.Retry when job.State is SchemaRolloutJobStates.Completed or SchemaRolloutJobStates.Failed && job.Reported.Failed > 0 => job with
            {
                State = SchemaRolloutJobStates.Queued,
                Phase = SchemaRolloutJobPhases.Retry,
                Round = job.Round + 1,
            },
            string => null,
        };

    private static string RejectMessage(StoredSchemaRolloutJob job, string action) =>
        action switch
        {
            SchemaRolloutJobActions.Retry when job.State is SchemaRolloutJobStates.Completed or SchemaRolloutJobStates.Failed => "This job has no failed databases to retry.",
            SchemaRolloutJobActions.Retry => "Retry is available once the job has finished.",
            SchemaRolloutJobActions.Pause => $"Only queued or running jobs can be paused; this job is {job.State}.",
            string => $"Only paused jobs can be resumed; this job is {job.State}.",
        };

    private async ValueTask<SchemaVersionStorageFailure?> ApplyControlsAsync(CancellationToken cancellationToken)
    {
        var pending = await jobs.PendingControlsAsync(ControlScan, cancellationToken);
        if (pending is SchemaVersionStorageFailure failed)
        {
            return failed;
        }

        if (pending is IReadOnlyList<SchemaRolloutJobControl> controls)
        {
            foreach (var control in controls)
            {
                var found = await jobs.GetJobAsync(control.ProjectId, control.JobId, cancellationToken);
                if (found is SchemaVersionStorageFailure readFailure)
                {
                    return readFailure;
                }

                if (found is not StoredSchemaRolloutJob job)
                {
                    continue;
                }

                if (control.Seq > job.ControlSeq)
                {
                    var next = Transition(job, control.Action) is { } moved ? moved with { Message = null } : job;
                    if (await jobs.SaveJobAsync(next with { ControlSeq = control.Seq }, cancellationToken) is SchemaVersionStorageFailure saveFailure)
                    {
                        return saveFailure;
                    }
                }

                if (await jobs.AcknowledgeAsync(control, cancellationToken) is SchemaVersionStorageFailure deleteFailure)
                {
                    return deleteFailure;
                }
            }
        }

        return null;
    }

    private async ValueTask<SchemaJobStepOutcome> RunPageAsync(StoredSchemaRolloutJob job, CancellationToken cancellationToken)
    {
        var running = job.State == SchemaRolloutJobStates.Running ? job : job with { State = SchemaRolloutJobStates.Running, Message = null };
        var template = await templates.GetAsync(running.ProjectId, running.Selector.Template, running.Selector.Version, cancellationToken);
        return template switch
        {
            StoredSchemaTemplate when running.Phase == SchemaRolloutJobPhases.Retry => await RetryPageAsync(running, cancellationToken),
            StoredSchemaTemplate => await ScanPageAsync(running, cancellationToken),
            SchemaTemplateMissing missing => await FinishAsync(running, SchemaRolloutJobStates.Failed, missing.Message, cancellationToken),
            SchemaVersionStorageFailure failure => new SchemaJobStepDeferred(failure.Message),
        };
    }

    private async ValueTask<SchemaJobStepOutcome> ScanPageAsync(StoredSchemaRolloutJob job, CancellationToken cancellationToken)
    {
        if (job.Batch is { } stored)
        {
            return await ProcessScanAsync(job, stored, true, cancellationToken);
        }

        var selector = job.Selector;
        var mode = new CrossTenantDirectoryMode(selector.Environment, selector.Service, selector.Template, selector.FromVersion, null);
        var spec = new DatabaseDirectorySpec(mode, selector.Name, PageSize, job.Cursor, false);
        var page = await systemStore.QueryDatabaseDirectoryAsync(job.ProjectId, spec, cancellationToken);
        return page switch
        {
            DatabaseDirectorySlice slice => await jobs.SaveJobAsync(job with { Batch = slice }, cancellationToken) switch
            {
                StoredSchemaRolloutJob saved => await ProcessScanAsync(saved, slice, false, cancellationToken),
                SchemaVersionStorageFailure failure => new SchemaJobStepDeferred(failure.Message),
            },
            SystemValidation invalid => await FinishAsync(job, SchemaRolloutJobStates.Failed, $"The database selection could not be read: {invalid.Message}", cancellationToken),
            SystemStorageError error => new SchemaJobStepDeferred(error.Message),
        };
    }

    private async ValueTask<SchemaJobStepOutcome> ProcessScanAsync(
        StoredSchemaRolloutJob job,
        DatabaseDirectorySlice slice,
        bool replay,
        CancellationToken cancellationToken)
    {
        var counters = job.Scanned;
        var targets = new List<DatabaseInfo>(slice.Items.Count);
        foreach (var database in slice.Items)
        {
            if (database.Tenant is { Version: { } bound } && bound > job.Selector.Version)
            {
                counters = counters.Add(SchemaRolloutStates.Blocked);
                continue;
            }

            targets.Add(database);
        }

        var results = await RunAsync(job, targets, cancellationToken);
        if (results is not { } items)
        {
            return new SchemaJobStepDeferred("The rollout batch could not be run.");
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var item = items[i];
            counters = counters.Add(item.State);
            SaveSchemaJobOutcome recorded = item.State == SchemaRolloutStates.Failed
                ? await jobs.SaveItemAsync(job, targets[i].Id, targets[i].Name, SchemaRolloutStates.Failed, item.Error, cancellationToken)
                : replay ? await jobs.DeleteItemAsync(job.Id, targets[i].Id, cancellationToken) : new SchemaJobSaved();
            if (recorded is SchemaVersionStorageFailure failure)
            {
                return new SchemaJobStepDeferred(failure.Message);
            }
        }

        var advanced = job with { Scanned = counters, Cursor = slice.NextCursor, Batch = null };
        return slice.NextCursor is null
            ? await FinishAsync(advanced, SchemaRolloutJobStates.Completed, null, cancellationToken)
            : await SaveProgressAsync(advanced, cancellationToken);
    }

    private async ValueTask<SchemaJobStepOutcome> RetryPageAsync(StoredSchemaRolloutJob job, CancellationToken cancellationToken)
    {
        var candidates = await jobs.RetryCandidatesAsync(job, PageSize, cancellationToken);
        if (candidates is SchemaVersionStorageFailure failure)
        {
            return new SchemaJobStepDeferred(failure.Message);
        }

        IReadOnlyList<SchemaRolloutJobItem> items = candidates is IReadOnlyList<SchemaRolloutJobItem> listed ? listed : [];
        if (items.Count == 0)
        {
            return await FinishAsync(job, SchemaRolloutJobStates.Completed, null, cancellationToken);
        }

        var targets = new List<DatabaseInfo>(items.Count);
        foreach (var item in items)
        {
            var lookup = await systemStore.GetDatabaseByNameAsync(job.ProjectId, item.Database, cancellationToken);
            SaveSchemaJobOutcome outcome = lookup switch
            {
                DatabaseInfo database when !DatabaseReadiness.IsReady(database) => await jobs.SaveItemAsync(job, item.DatabaseId, item.Database, SchemaRolloutStates.Blocked, DatabaseReadiness.Message, cancellationToken),
                DatabaseInfo database when string.Equals(database.Id, item.DatabaseId, StringComparison.Ordinal) => Keep(targets, database),
                DatabaseInfo => await jobs.SaveItemAsync(job, item.DatabaseId, item.Database, SchemaRolloutStates.Blocked, "The database was replaced after this job started.", cancellationToken),
                SystemNotFound => await jobs.SaveItemAsync(job, item.DatabaseId, item.Database, SchemaRolloutStates.Blocked, "The database no longer exists.", cancellationToken),
                SystemStorageError error => new SchemaVersionStorageFailure(error.Message),
            };
            if (outcome is SchemaVersionStorageFailure lookupFailure)
            {
                return new SchemaJobStepDeferred(lookupFailure.Message);
            }
        }

        var results = await RunAsync(job, targets, cancellationToken);
        if (results is not { } ran)
        {
            return new SchemaJobStepDeferred("The rollout batch could not be run.");
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var saved = await jobs.SaveItemAsync(job, targets[i].Id, targets[i].Name, Bucket(ran[i].State), ran[i].Error, cancellationToken);
            if (saved is SchemaVersionStorageFailure saveFailure)
            {
                return new SchemaJobStepDeferred(saveFailure.Message);
            }
        }

        return await SaveProgressAsync(job, cancellationToken);
    }

    private static SchemaJobSaved Keep(List<DatabaseInfo> targets, DatabaseInfo database)
    {
        targets.Add(database);
        return new SchemaJobSaved();
    }

    private async ValueTask<IReadOnlyList<SchemaRolloutItem>?> RunAsync(StoredSchemaRolloutJob job, List<DatabaseInfo> targets, CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return [];
        }

        var local = targets.Where(db => DatabaseRegions.AllowsRegion(db.Regions, config.Region)).ToArray();
        if (local.Length == targets.Count)
        {
            return (await rollouts.RunAsync(job, targets, cancellationToken)).Items;
        }

        var results = new Dictionary<string, SchemaRolloutItem>(StringComparer.Ordinal);
        if (local.Length > 0)
        {
            foreach (var item in (await rollouts.RunAsync(job, local, cancellationToken)).Items)
            {
                results[item.Database] = item;
            }
        }

        foreach (var peer in peers.GetPeers().OrderByDescending(peer => peers.IsReachable(peer.Node)).ThenBy(static peer => peer.Node, StringComparer.Ordinal))
        {
            if (results.Count == targets.Count)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var pending = targets.Where(db => !results.ContainsKey(db.Name) && DatabaseRegions.AllowsRegion(db.Regions, peer.Region))
                .Select(static db => new SchemaJobTarget(db.Name, db.Id, db.CreatedAt)).ToArray();
            if (pending.Length == 0)
            {
                continue;
            }

            var batch = new RegionalSchemaBatch(job.ProjectId, job.Id, pending);
            var response = await client.SendBatchAsync(peer, batch, cancellationToken);
            foreach (var item in response.Items)
            {
                if (pending.Any(target => target.Name == item.Database))
                {
                    results[item.Database] = item;
                }
            }
        }

        return targets.Select(db => results.GetValueOrDefault(db.Name) ?? new SchemaRolloutItem(
            db.Name, SchemaRolloutStates.Failed, [], "The hosting region could not process this database. Retry when it is available.")).ToArray();
    }

    private static string Bucket(string state) =>
        state switch
        {
            SchemaRolloutStates.Applied or SchemaRolloutStates.Current or SchemaRolloutStates.Planned => SchemaRolloutStates.Applied,
            SchemaRolloutStates.Pending => SchemaRolloutStates.Pending,
            SchemaRolloutStates.Blocked => SchemaRolloutStates.Blocked,
            string => SchemaRolloutStates.Failed,
        };

    private ValueTask<SchemaJobStepOutcome> SaveProgressAsync(StoredSchemaRolloutJob job, CancellationToken cancellationToken) =>
        SaveReportedAsync(job, null, cancellationToken);

    private ValueTask<SchemaJobStepOutcome> FinishAsync(StoredSchemaRolloutJob job, string state, string? reason, CancellationToken cancellationToken) =>
        SaveReportedAsync(job with { State = state, Batch = null }, reason ?? string.Empty, cancellationToken);

    private async ValueTask<SchemaJobStepOutcome> SaveReportedAsync(StoredSchemaRolloutJob job, string? message, CancellationToken cancellationToken)
    {
        var counted = await jobs.CountItemsAsync(job.Id, cancellationToken);
        if (counted is SchemaVersionStorageFailure countFailure)
        {
            return new SchemaJobStepDeferred(countFailure.Message);
        }

        var counts = counted is SchemaRetryCounts found ? found : default;
        var scanned = job.Scanned;
        var reported = job with
        {
            Reported = new SchemaRolloutJobCounters(
                scanned.Processed,
                scanned.Applied + counts.Applied,
                scanned.Pending + counts.Pending,
                scanned.Blocked + counts.Blocked,
                counts.Failed),
        };
        var final = message switch
        {
            null => reported,
            { Length: 0 } => reported with { Message = Summary(reported) },
            string reason => reported with { Message = reason },
        };
        var saved = await jobs.SaveJobAsync(final, cancellationToken);
        return saved switch
        {
            StoredSchemaRolloutJob => new SchemaJobStepDone(),
            SchemaVersionStorageFailure failure => new SchemaJobStepDeferred(failure.Message),
        };
    }

    private static string Summary(StoredSchemaRolloutJob job)
    {
        var prefix = job.Selector.Preview ? "Preview only. No databases changed. " : string.Empty;
        var failed = job.Reported.Failed > 0
            ? $" {job.Reported.Failed} failed. Retry revisits only those databases."
            : string.Empty;
        return $"{prefix}Checked {job.Reported.Processed} databases.{failed}";
    }
}
