using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed record AppDataReadOptions(string? BindingName, string EndpointGroup, long BytesIn = 0, string? Collection = null);

public sealed record AppDataReadContext(AppDataTarget Target, DocumentEngine Engine, TemplateDatabaseRead? Template)
{
    public AppScopedData Scoped { get; init; } = null!;
}

public sealed record AppDataReadResult(HostCallResult Outcome, long RowsRead = 0, long BytesOut = 0, int StatusCode = StatusCodes.Status200OK, string? MissingCollection = null)
{
    public static AppDataReadResult Ok(JsonElement result, long rowsRead, long bytesOut) =>
        new(new HostAnswer(result), rowsRead, bytesOut, StatusCodes.Status200OK);

    public static AppDataReadResult Failed(HostFailure failure) =>
        new(failure, 0, 0, AppDataAccess.StatusCodeFor(failure));

    public static AppDataReadResult CollectionMissing(string collectionName) =>
        new(AppDataAccess.MapCollectionNotFound(new CollectionNotFound(collectionName)), 0, 0, StatusCodes.Status404NotFound, collectionName);
}

public sealed record AppDataWriteOptions(string? BindingName, string EndpointGroup, long BytesIn = 0, bool IsBatch = false, bool IsDelete = false, string? Collection = null);

public sealed record AppDataWriteContext(AppDataTarget Target, DocumentEngine Engine, AppDataBatchReservation Batch)
{
    public AppScopedData Scoped { get; init; } = null!;
}

public readonly record struct AppDataPurgeTarget(string Collection, string? DocumentId, bool CreatedOnly = false, bool AllDocuments = false)
{
    public static AppDataPurgeTarget Created(string collection) => new(collection, null, CreatedOnly: true);
    public static AppDataPurgeTarget Document(string collection, string id) => new(collection, id);
    public static AppDataPurgeTarget WholeCollection(string collection) => new(collection, null, AllDocuments: true);
}

public sealed record AppDataWriteResult(
    HostCallResult Outcome,
    long RowsWritten = 0,
    long BytesOut = 0,
    long Operations = 1,
    int StatusCode = StatusCodes.Status200OK,
    IReadOnlyList<AppDataPurgeTarget>? Purges = null,
    string? Bookmark = null,
    string? MissingCollection = null)
{
    public static AppDataWriteResult Ok(
        JsonElement result,
        long rowsWritten,
        long bytesOut,
        IReadOnlyList<AppDataPurgeTarget>? purges = null,
        long operations = 1,
        string? bookmark = null) =>
        new(new HostAnswer(result), rowsWritten, bytesOut, operations, StatusCodes.Status200OK, purges, bookmark);

    public static AppDataWriteResult Failed(HostFailure failure, long operations = 0) =>
        new(failure, 0, 0, operations, AppDataAccess.StatusCodeFor(failure));

    public static AppDataWriteResult CollectionMissing(string collectionName) =>
        new(AppDataAccess.MapCollectionNotFound(new CollectionNotFound(collectionName)), 0, 0, 0, StatusCodes.Status404NotFound, MissingCollection: collectionName);
}

public sealed class AppDataBatchReservation : IDisposable
{
    private readonly OperationAllowance? _allowance;
    private readonly bool _confirmed;
    private int _reserved;
    private int _committed;

    internal AppDataBatchReservation(OperationAllowance? allowance, bool confirmed)
    {
        _allowance = allowance;
        _confirmed = confirmed;
    }

    public static AppDataBatchReservation Unrestricted => new(null, true);

    public int Committed => _committed;

    public bool TryReserve(int count)
    {
        if (count < 0 || (_allowance is not null && !_allowance.TryReserve(count)))
        {
            return false;
        }

        _reserved += count;
        return true;
    }

    public void Commit(int count)
    {
        if (count <= 0)
        {
            return;
        }

        _reserved = Math.Max(0, _reserved - count);
        _committed += count;
    }

    public HostFailure ExceededFailure() => _confirmed
        ? HostFailure.Quota("This batch exceeds the remaining monthly database operation allowance.")
        : HostFailure.Unavailable("Could not confirm the remaining operation allowance. Retry shortly.");

    public void Dispose()
    {
        if (_reserved > 0)
        {
            _allowance?.Release(_reserved);
            _reserved = 0;
        }
    }
}

public sealed partial class AppDataAccess(
    AppDataTargets targets,
    DocumentEngine engine,
    DatabaseCatchUp catchUp,
    ReplicationCoordinator coordinator,
    TenantReadView tenantReadView,
    SchemaRolloutService schemaRollouts,
    BillingStore billing,
    MetricsAggregator metrics,
    CloudflarePurgeQueue purgeQueue,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<AppDataAccess> logger)
{
    private static readonly JsonElement CachedNullElement = CreateNullElement();

    private const int MaxCollectionRetries = 16;

    private readonly record struct QuotaAcquired(OperationAllowance? SingleAllowance, AppDataBatchReservation? Batch);
    private readonly union QuotaAcquireOutcome(QuotaAcquired, HostFailure);

    public async ValueTask<HostCallResult> ExecuteReadAsync(
        AppInvocation invocation,
        AppDataReadOptions options,
        Func<AppDataReadContext, CancellationToken, ValueTask<AppDataReadResult>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        var started = timeProvider.GetTimestamp();
        try
        {
            return await targets.ResolveAsync(invocation, options.BindingName, write: false, cancellationToken).ConfigureAwait(false) switch
            {
                HostFailure targetFailure => targetFailure,
                AppDataTarget target => await ExecuteReadForTargetAsync(invocation, target, options, action, started, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<HostCallResult> ExecuteReadForTargetAsync(
        AppInvocation invocation,
        AppDataTarget target,
        AppDataReadOptions options,
        Func<AppDataReadContext, CancellationToken, ValueTask<AppDataReadResult>> action,
        long started,
        CancellationToken cancellationToken)
    {
        var quota = await AcquireQuotaAsync(target, isWrite: false, isBatch: false, isDelete: false, cancellationToken).ConfigureAwait(false);
        if (quota is HostFailure quotaFailure)
        {
            return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, quotaFailure);
        }

        var singleAllowance = quota switch
        {
            QuotaAcquired acquired => acquired.SingleAllowance,
            HostFailure => null,
        };
        var singleReleased = false;
        var singleConsumed = false;
        try
        {
            if (await EnsureReadGateAsync(target.EngineKey, cancellationToken).ConfigureAwait(false) is { } gateFailure)
            {
                return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, gateFailure);
            }

            return await tenantReadView.ResolveAsync(target.Database, target.EngineKey, cancellationToken).ConfigureAwait(false) switch
            {
                ApiServiceUnavailable => RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, HostFailure.Unavailable("The database schema is temporarily unavailable. Retry shortly.")),
                LiveDatabaseRead => await RunReadWithCatchUpAsync(invocation, target, template: null, options, action, started, singleAllowance, () => singleConsumed = true, cancellationToken).ConfigureAwait(false),
                TemplateDatabaseRead resolvedTemplate => await RunReadWithCatchUpAsync(invocation, target, resolvedTemplate, options, action, started, singleAllowance, () => singleConsumed = true, cancellationToken).ConfigureAwait(false),
            };
        }
        finally
        {
            if (!singleConsumed)
            {
                ReleaseSingle(singleAllowance, ref singleReleased);
            }
        }
    }

    private async ValueTask<HostCallResult> RunReadWithCatchUpAsync(
        AppInvocation invocation,
        AppDataTarget target,
        TemplateDatabaseRead? template,
        AppDataReadOptions options,
        Func<AppDataReadContext, CancellationToken, ValueTask<AppDataReadResult>> action,
        long started,
        OperationAllowance? singleAllowance,
        Action markConsumed,
        CancellationToken cancellationToken)
    {
        _ = singleAllowance;
        string? confirmedAbsent = null;
        if (template is null
            && options.Collection is { Length: > 0 } collection
            && !engine.HoldsCollection(target.EngineKey, collection)
            && engine.DatabaseExists(target.EngineKey))
        {
            var lookup = await catchUp.FindCollectionAsync(target.EngineKey, collection, cancellationToken).ConfigureAwait(false);
            if (lookup is PeersUndecided)
            {
                return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."));
            }

            if (lookup is false)
            {
                confirmedAbsent = collection;
            }
        }

        var readContext = new AppDataReadContext(target, engine, template)
        {
            Scoped = CreateScopedData(invocation, target, template),
        };
        var result = await action(readContext, cancellationToken).ConfigureAwait(false);
        if (template is null && result.MissingCollection is { Length: > 0 } missing && !string.Equals(confirmedAbsent, missing, StringComparison.Ordinal))
        {
            switch (await catchUp.FindCollectionAsync(target.EngineKey, missing, cancellationToken).ConfigureAwait(false))
            {
                case PeersUndecided:
                    result = AppDataReadResult.Failed(HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."));
                    break;
                case true:
                    result = await action(readContext, cancellationToken).ConfigureAwait(false);
                    break;
                case false:
                    break;
            }
        }

        var ops = result.Outcome is HostAnswer ? 1L : 0L;
        if (ops > 0)
        {
            markConsumed();
        }

        RecordMetrics(target, options.EndpointGroup, started, result.StatusCode, options.BytesIn, result.BytesOut, result.RowsRead, 0, ops);
        return result.Outcome;
    }

    public async ValueTask<HostCallResult> ExecuteWriteAsync(
        AppInvocation invocation,
        AppDataWriteOptions options,
        Func<AppDataWriteContext, CancellationToken, ValueTask<AppDataWriteResult>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        var started = timeProvider.GetTimestamp();
        try
        {
            return await targets.ResolveAsync(invocation, options.BindingName, write: true, cancellationToken).ConfigureAwait(false) switch
            {
                HostFailure targetFailure => targetFailure,
                AppDataTarget target => await ExecuteWriteForTargetAsync(invocation, target, options, action, started, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<HostCallResult> ExecuteWriteForTargetAsync(
        AppInvocation invocation,
        AppDataTarget target,
        AppDataWriteOptions options,
        Func<AppDataWriteContext, CancellationToken, ValueTask<AppDataWriteResult>> action,
        long started,
        CancellationToken cancellationToken) =>
        await AcquireQuotaAsync(target, isWrite: true, options.IsBatch, options.IsDelete, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure quotaFailure => RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, quotaFailure),
            QuotaAcquired acquired => await RunWriteWithQuotaAsync(invocation, target, acquired, options, action, started, cancellationToken).ConfigureAwait(false),
        };

    private async ValueTask<HostCallResult> RunWriteWithQuotaAsync(
        AppInvocation invocation,
        AppDataTarget target,
        QuotaAcquired acquired,
        AppDataWriteOptions options,
        Func<AppDataWriteContext, CancellationToken, ValueTask<AppDataWriteResult>> action,
        long started,
        CancellationToken cancellationToken)
    {
        var singleReleased = false;
        var singleConsumed = false;
        using var batch = acquired.Batch ?? AppDataBatchReservation.Unrestricted;
        try
        {
            if (await EnsureReadGateAsync(target.EngineKey, cancellationToken).ConfigureAwait(false) is { } gateFailure)
            {
                return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, gateFailure);
            }

            if (await EnsureSchemaBeforeWriteAsync(target.Database, cancellationToken).ConfigureAwait(false) is { } schemaFailure)
            {
                return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, schemaFailure);
            }

            string? confirmedAbsent = null;
            if (options.Collection is { Length: > 0 } collection
                && !engine.HoldsCollection(target.EngineKey, collection)
                && engine.DatabaseExists(target.EngineKey))
            {
                var lookup = await catchUp.FindCollectionAsync(target.EngineKey, collection, cancellationToken).ConfigureAwait(false);
                if (lookup is PeersUndecided)
                {
                    return RecordFailure(target, options.EndpointGroup, started, options.BytesIn, 0, HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."));
                }

                if (lookup is false)
                {
                    confirmedAbsent = collection;
                }
            }

            var writeContext = new AppDataWriteContext(target, engine, batch)
            {
                Scoped = CreateScopedData(invocation, target, template: null),
            };
            var slot = coordinator.BeginCommitScope();
            var result = await action(writeContext, cancellationToken).ConfigureAwait(false);
            HashSet<string>? sought = null;
            while (result.MissingCollection is { Length: > 0 } missing
                && !string.Equals(confirmedAbsent, missing, StringComparison.Ordinal)
                && (sought ??= new HashSet<string>(StringComparer.Ordinal)).Count < MaxCollectionRetries
                && sought.Add(missing))
            {
                switch (await catchUp.FindCollectionAsync(target.EngineKey, missing, cancellationToken).ConfigureAwait(false))
                {
                    case PeersUndecided:
                        result = AppDataWriteResult.Failed(HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."));
                        break;
                    case true:
                        slot = coordinator.BeginCommitScope();
                        result = await action(writeContext, cancellationToken).ConfigureAwait(false);
                        break;
                    case false:
                        break;
                }
            }

            AppBookmarks.Record(invocation, slot, target.EngineKey, result.RowsWritten > 0 ? engine : null);
            if (result.Outcome is HostAnswer)
            {
                EnqueuePurges(target, result.Purges);
            }

            var ops = options.IsBatch ? Math.Max(result.Operations, batch.Committed) : result.Operations;
            if (!options.IsBatch && ops > 0)
            {
                singleConsumed = true;
            }

            RecordMetrics(target, options.EndpointGroup, started, result.StatusCode, options.BytesIn, result.BytesOut, 0, result.RowsWritten, ops);
            return result.Outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
        finally
        {
            if (!singleConsumed)
            {
                ReleaseSingle(acquired.SingleAllowance, ref singleReleased);
            }
        }
    }

    public async ValueTask<HostCallResult> RecordTenantLookupAsync(
        AppInvocation invocation,
        string? bindingName,
        string? externalId,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        var started = timeProvider.GetTimestamp();
        try
        {
            return await targets.ResolveTenantAsync(invocation, bindingName, externalId, cancellationToken).ConfigureAwait(false) switch
            {
                HostFailure failure => failure,
                AppTenantResolved tenant => await CompleteTenantLookupAsync(tenant, started, bytesIn, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<HostCallResult> CompleteTenantLookupAsync(AppTenantResolved tenant, long started, long bytesIn, CancellationToken cancellationToken)
    {
        var quota = await AcquireQuotaAsync(tenant.Target, isWrite: false, isBatch: false, isDelete: false, cancellationToken).ConfigureAwait(false);
        if (quota is HostFailure quotaFailure)
        {
            return RecordFailure(tenant.Target, EndpointGroups.Databases, started, bytesIn, 0, quotaFailure);
        }

        var payload = ToJsonElement(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tenantId"] = tenant.TenantId,
                ["externalId"] = tenant.ExternalId,
                ["database"] = tenant.BindingName,
            },
            out var bytesOut);
        RecordMetrics(tenant.Target, EndpointGroups.Databases, started, StatusCodes.Status200OK, bytesIn, bytesOut, 0, 0, 1);
        return new HostAnswer(payload);
    }

    private async ValueTask<QuotaAcquireOutcome> AcquireQuotaAsync(
        AppDataTarget target,
        bool isWrite,
        bool isBatch,
        bool isDelete,
        CancellationToken cancellationToken)
    {
        if (isDelete)
        {
            return new QuotaAcquired(null, isBatch ? AppDataBatchReservation.Unrestricted : null);
        }

        var projectId = target.Database.ProjectId;
        var monthly = billing.MarkAssignedPlan(
            target.OwnerId,
            projectId,
            await billing.CheckMonthlyRequestQuotaAsync(target.OwnerId, projectId, cancellationToken).ConfigureAwait(false));
        return monthly switch
        {
            PlanLimitExceeded => HostFailure.Quota("Monthly database operation allowance has been reached."),
            BillingStorageError error => LogQuotaStorageError(projectId, error, "Could not confirm the remaining operation allowance. Retry shortly."),
            QuotaAvailable available => await AcquireAfterMonthlyQuotaAsync(target, projectId, available, isWrite, isBatch, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<QuotaAcquireOutcome> AcquireAfterMonthlyQuotaAsync(
        AppDataTarget target,
        string projectId,
        QuotaAvailable available,
        bool isWrite,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        if (isWrite)
        {
            var storage = billing.MarkAssignedPlan(
                target.OwnerId,
                projectId,
                await billing.CheckStorageQuotaCachedAsync(target.OwnerId, projectId, cancellationToken).ConfigureAwait(false));
            HostFailure? storageFailure = storage switch
            {
                QuotaAvailable => null,
                PlanLimitExceeded => HostFailure.Quota("Project storage limit has been reached."),
                BillingStorageError error => LogQuotaStorageError(projectId, error, "Could not confirm the remaining storage allowance. Retry shortly."),
            };
            if (storageFailure is not null)
            {
                return storageFailure;
            }
        }

        if (isBatch)
        {
            if (available.Operations is not { } operations)
            {
                return new QuotaAcquired(null, AppDataBatchReservation.Unrestricted);
            }

            var confirmed = await operations.RefillAsync(projectId, DocumentEngine.MaxBulkDocuments, cancellationToken).ConfigureAwait(false);
            return !confirmed && !operations.HasRemaining
                ? HostFailure.Unavailable("Could not confirm the remaining operation allowance. Retry shortly.")
                : new QuotaAcquired(null, new AppDataBatchReservation(operations, confirmed));
        }

        if (available.Operations is { } allowance)
        {
            if (!allowance.TryReserve(1))
            {
                if (!await allowance.RefillAsync(projectId, 1, cancellationToken).ConfigureAwait(false))
                {
                    return HostFailure.Unavailable("Could not confirm the remaining operation allowance. Retry shortly.");
                }

                if (!allowance.TryReserve(1))
                {
                    return HostFailure.Quota("Monthly database operation allowance has been reached.");
                }
            }

            return new QuotaAcquired(allowance, null);
        }

        return new QuotaAcquired(null, null);
    }

    private HostFailure LogQuotaStorageError(string projectId, BillingStorageError error, string message)
    {
        LogQuotaCheckFailed(logger, projectId, error.Message);
        return HostFailure.Unavailable(message);
    }

    private async ValueTask<HostFailure?> EnsureReadGateAsync(string engineKey, CancellationToken cancellationToken) =>
        coordinator.CheckReadGate(engineKey) is GateOpen or GateStale
            ? null
            : await coordinator.PassReadGateAsync(engineKey, cancellationToken).ConfigureAwait(false) switch
            {
                GateOpen or GateStale => null,
                GateCatchingUp => HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."),
                GateUnavailable => HostFailure.Unavailable("This database is temporarily unavailable on this server. Retry shortly."),
                GateMissing => HostFailure.Unavailable(ReplicationCoordinator.DataMissingMessage),
            };

    private async ValueTask<HostFailure?> EnsureSchemaBeforeWriteAsync(DatabaseInfo database, CancellationToken cancellationToken) =>
        await schemaRollouts.EnsureBeforeWriteAsync(database, cancellationToken).ConfigureAwait(false) switch
        {
            SchemaTemplateNotBound or SchemaTemplateCurrent or SchemaTemplateApplied => null,
            SchemaTemplateBlocked => new HostFailure("conflict", "This database requires a reviewed schema update before writes."),
            SchemaTemplateFailed failed => LogSchemaFailure(failed),
        };

    private HostFailure LogSchemaFailure(SchemaTemplateFailed failed)
    {
        LogSchemaActivationFailed(logger, failed.Database, failed.Template, failed.Version, failed.Message);
        return HostFailure.Unavailable("The database schema could not be prepared before writing. Nothing was written. Retry shortly.");
    }

    private void EnqueuePurges(AppDataTarget target, IReadOnlyList<AppDataPurgeTarget>? purges)
    {
        if (purges is null || purges.Count == 0)
        {
            return;
        }

        var projectId = target.Database.ProjectId;
        var databaseName = target.Database.Name;
        for (var i = 0; i < purges.Count; i++)
        {
            var item = purges[i];
            if (string.IsNullOrEmpty(item.Collection))
            {
                continue;
            }

            if (item.AllDocuments)
            {
                purgeQueue.EnqueueCollection(projectId, databaseName, item.Collection);
            }
            else if (item.CreatedOnly)
            {
                purgeQueue.EnqueueCreatedDocument(projectId, databaseName, item.Collection);
            }
            else
            {
                purgeQueue.EnqueueDocument(projectId, databaseName, item.Collection, item.DocumentId);
            }
        }
    }

    private HostFailure RecordFailure(AppDataTarget target, string endpointGroup, long started, long bytesIn, long operations, HostFailure failure)
    {
        RecordMetrics(target, endpointGroup, started, StatusCodeFor(failure), bytesIn, 0, 0, 0, operations);
        return failure;
    }

    private void RecordMetrics(AppDataTarget target, string endpointGroup, long startedTimestamp, int statusCode, long bytesIn, long bytesOut, long rowsRead, long rowsWritten, long operations)
    {
        var latencyUs = Math.Max(0L, (long)timeProvider.GetElapsedTime(startedTimestamp).TotalMicroseconds);
        metrics.Record(target.Database.ProjectId, target.Database.Name, endpointGroup, endpointGroup, config.Region, statusCode, latencyUs, bytesIn, bytesOut, rowsRead, rowsWritten, operations, target.OwnerId);
    }

    private static void ReleaseSingle(OperationAllowance? allowance, ref bool released)
    {
        if (allowance is not null && !released)
        {
            allowance.Release(1);
            released = true;
        }
    }

    [LoggerMessage(EventId = 8610, Level = LogLevel.Warning, Message = "Hosted app quota check for project {ProjectId} failed: {Reason}")]
    private static partial void LogQuotaCheckFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(EventId = 8611, Level = LogLevel.Warning, Message = "Hosted app database {Database} could not activate schema template {Template} v{Version}: {Reason}")]
    private static partial void LogSchemaActivationFailed(ILogger logger, string database, string template, int version, string reason);
}
