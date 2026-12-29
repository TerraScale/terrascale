using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Hosting.Data;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppQueueStore
{
    public async ValueTask<AppQueueAckOutcome> AckAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        string id,
        string lease,
        string? tenant = "",
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!ValidateSettlementInput(queue, tenant, id, lease, out var invalid))
        {
            return invalid!;
        }

        AppQueueAckOutcome? captured = null;
        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsDelete: true, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                var loaded = await LoadActiveLeaseAsync(ctx.Engine, ctx.Target.EngineKey, queue, tenant, id, lease, ct)
                    .ConfigureAwait(false);
                if (loaded is not ActiveQueueLease active)
                {
                    return HandleLeaseMiss(loaded, static lost => lost, static fail => fail, out captured);
                }

                if (_options.KeepCompletedKeys && active.Record.Key is not null)
                {
                    var patch = new JsonObject
                    {
                        [AppQueueFormat.State] = AppQueueFormat.Done,
                        [AppQueueFormat.FinishedAt] = active.NowMs,
                        [AppQueueFormat.UnsetKey] = new JsonArray(
                            AppQueueFormat.Payload,
                            AppQueueFormat.LeaseOwner,
                            AppQueueFormat.LeaseId,
                            AppQueueFormat.LastError),
                    };

                    var updated = await ctx.Engine.UpdateDocumentConditionalAsync(
                        ctx.Target.EngineKey,
                        AppQueueFormat.Collection,
                        id,
                        JsonSerializer.SerializeToElement(patch),
                        partial: true,
                        FormatVersion(active.Record.Version),
                        ct).ConfigureAwait(false);

                    return FinishConditionalWrite(
                        updated,
                        id,
                        _ => new AppQueueAcked(id, Retained: true),
                        static lost => lost,
                        static fail => fail,
                        out captured);
                }

                var deleted = await ctx.Engine.DeleteDocumentConditionalAsync(
                    ctx.Target.EngineKey,
                    AppQueueFormat.Collection,
                    id,
                    FormatVersion(active.Record.Version),
                    ct).ConfigureAwait(false);

                return FinishConditionalDelete(deleted, id, out captured);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    public async ValueTask<AppQueueRetryOutcome> RetryAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        string id,
        string lease,
        TimeSpan? delay = null,
        string? error = null,
        string? tenant = "",
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!ValidateSettlementInput(queue, tenant, id, lease, out var invalid))
        {
            return invalid!;
        }

        if (delay is { } explicitDelay && (explicitDelay < TimeSpan.Zero || explicitDelay > TimeSpan.FromSeconds(AppQueueFormat.MaxDelaySeconds)))
        {
            return HostFailure.Invalid($"delaySeconds must be between 0 and {AppQueueFormat.MaxDelaySeconds}.");
        }

        AppQueueRetryOutcome? captured = null;
        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                var loaded = await LoadActiveLeaseAsync(ctx.Engine, ctx.Target.EngineKey, queue, tenant, id, lease, ct)
                    .ConfigureAwait(false);
                if (loaded is not ActiveQueueLease active)
                {
                    return HandleLeaseMiss(loaded, static lost => lost, static fail => fail, out captured);
                }

                if (active.Record.Attempts >= active.Record.MaxAttempts)
                {
                    var dead = await WriteDeadLetterAsync(
                        ctx.Engine,
                        ctx.Target.EngineKey,
                        active.Record,
                        active.NowMs,
                        AppQueueFormat.ReasonMaxAttempts,
                        error,
                        ct).ConfigureAwait(false);

                    return FinishConditionalWrite(
                        dead,
                        id,
                        _ => new AppQueueDeadLettered(id, AppQueueFormat.ReasonMaxAttempts, active.Record.Attempts),
                        static lost => lost,
                        static fail => fail,
                        out captured);
                }

                var wait = delay ?? Backoff(active.Record.Attempts);
                var visibleAtMs = active.NowMs + AppQueueFormat.CeilMilliseconds(wait);
                var patch = new JsonObject
                {
                    [AppQueueFormat.State] = AppQueueFormat.Ready,
                    [AppQueueFormat.VisibleAt] = visibleAtMs,
                    [AppQueueFormat.UnsetKey] = new JsonArray(AppQueueFormat.LeaseOwner, AppQueueFormat.LeaseId),
                };
                if (error is not null)
                {
                    patch[AppQueueFormat.LastError] = AppQueueFormat.TruncateError(error);
                }

                var updated = await ctx.Engine.UpdateDocumentConditionalAsync(
                    ctx.Target.EngineKey,
                    AppQueueFormat.Collection,
                    id,
                    JsonSerializer.SerializeToElement(patch),
                    partial: true,
                    FormatVersion(active.Record.Version),
                    ct).ConfigureAwait(false);

                return FinishConditionalWrite(
                    updated,
                    id,
                    _ => new AppQueueRetryScheduled(id, active.Record.Attempts, FromMs(visibleAtMs)),
                    static lost => lost,
                    static fail => fail,
                    out captured);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    public async ValueTask<AppQueueDeadLetterOutcome> DeadLetterAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        string id,
        string lease,
        string? reason = null,
        string? tenant = "",
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!ValidateSettlementInput(queue, tenant, id, lease, out var invalid))
        {
            return invalid!;
        }

        AppQueueDeadLetterOutcome? captured = null;
        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                var loaded = await LoadActiveLeaseAsync(ctx.Engine, ctx.Target.EngineKey, queue, tenant, id, lease, ct)
                    .ConfigureAwait(false);
                if (loaded is not ActiveQueueLease active)
                {
                    return HandleLeaseMiss(loaded, static lost => lost, static fail => fail, out captured);
                }

                var updated = await WriteDeadLetterAsync(
                    ctx.Engine,
                    ctx.Target.EngineKey,
                    active.Record,
                    active.NowMs,
                    AppQueueFormat.ReasonRejected,
                    reason,
                    ct).ConfigureAwait(false);

                return FinishConditionalWrite(
                    updated,
                    id,
                    _ => new AppQueueDeadLettered(id, AppQueueFormat.ReasonRejected, active.Record.Attempts),
                    static lost => lost,
                    static fail => fail,
                    out captured);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    public async ValueTask<AppQueueExtendOutcome> ExtendLeaseAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        string id,
        string lease,
        TimeSpan leaseDuration,
        string? tenant = "",
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!ValidateSettlementInput(queue, tenant, id, lease, out var invalid))
        {
            return invalid!;
        }

        if (leaseDuration < TimeSpan.FromSeconds(1) || leaseDuration > TimeSpan.FromSeconds(AppQueueFormat.MaxLeaseSeconds))
        {
            return HostFailure.Invalid($"leaseSeconds must be between 1 and {AppQueueFormat.MaxLeaseSeconds}.");
        }

        AppQueueExtendOutcome? captured = null;
        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                var loaded = await LoadActiveLeaseAsync(ctx.Engine, ctx.Target.EngineKey, queue, tenant, id, lease, ct)
                    .ConfigureAwait(false);
                if (loaded is not ActiveQueueLease active)
                {
                    return HandleLeaseMiss(loaded, static lost => lost, static fail => fail, out captured);
                }

                var expiresAtMs = active.NowMs + AppQueueFormat.CeilMilliseconds(leaseDuration);
                var patch = new JsonObject { [AppQueueFormat.VisibleAt] = expiresAtMs };
                var updated = await ctx.Engine.UpdateDocumentConditionalAsync(
                    ctx.Target.EngineKey,
                    AppQueueFormat.Collection,
                    id,
                    JsonSerializer.SerializeToElement(patch),
                    partial: true,
                    FormatVersion(active.Record.Version),
                    ct).ConfigureAwait(false);

                return FinishConditionalWrite(
                    updated,
                    id,
                    saved => new AppQueueExtended(id, lease, FromMs(expiresAtMs), saved.UpdatedAt),
                    static lost => lost,
                    static fail => fail,
                    out captured);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostFailure?> EnsureCollectionAsync(
        DocumentEngine engine,
        string engineKey,
        CancellationToken cancellationToken)
    {
        if (_ensured.ContainsKey(engineKey))
        {
            return null;
        }

        var gate = EnsureStripe(engineKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ensured.ContainsKey(engineKey))
            {
                return null;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var created = await engine.CreateCollectionAsync(
                    engineKey,
                    AppQueueFormat.CollectionDefinition(),
                    cancellationToken).ConfigureAwait(false);

                switch (created)
                {
                    case CollectionDefinition:
                        _ensured.TryAdd(engineKey, 0);
                        return null;
                    case CollectionAlreadyExists:
                        var indexError = await EnsureScanIndexAsync(engine, engineKey, cancellationToken).ConfigureAwait(false);
                        if (indexError is null)
                        {
                            _ensured.TryAdd(engineKey, 0);
                            return null;
                        }

                        if (indexError.Code == "not_found")
                        {
                            continue;
                        }

                        return indexError;
                    case EngineValidationFailure invalid:
                        return AppDataAccess.MapValidation(invalid);
                    case StorageFailure storage:
                        return AppDataAccess.MapStorage(storage);
                }
            }

            return HostFailure.Unavailable("Queue collection could not be initialized.");
        }
        finally
        {
            gate.Release();
        }
    }

    private static async ValueTask<HostFailure?> EnsureScanIndexAsync(
        DocumentEngine engine,
        string engineKey,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(engineKey, AppQueueFormat.Collection, cancellationToken)
            .ConfigureAwait(false);
        switch (existing)
        {
            case CollectionDefinition def when HasScanIndex(def):
                return null;
            case CollectionDefinition:
                break;
            case CollectionNotFound missing:
                return AppDataAccess.MapCollectionNotFound(missing);
            case StorageFailure storage:
                return AppDataAccess.MapStorage(storage);
        }

        var indexed = await engine.CreateIndexAsync(
            engineKey,
            AppQueueFormat.Collection,
            AppQueueFormat.ScanIndexRequest(),
            cancellationToken).ConfigureAwait(false);

        return indexed switch
        {
            CollectionDefinition => null,
            EngineValidationFailure or UniqueConstraintFailure => await engine.GetCollectionAsync(engineKey, AppQueueFormat.Collection, cancellationToken)
                .ConfigureAwait(false) switch
            {
                CollectionDefinition def when HasScanIndex(def) => null,
                CollectionDefinition => HostFailure.Unavailable("Queue index could not be created."),
                CollectionNotFound missing => AppDataAccess.MapCollectionNotFound(missing),
                StorageFailure storage => AppDataAccess.MapStorage(storage),
            },
            CollectionNotFound missing => AppDataAccess.MapCollectionNotFound(missing),
            ForeignKeyFailure foreign => AppDataAccess.MapForeignKey(foreign),
            StorageFailure storage => AppDataAccess.MapStorage(storage),
        };
    }

    private static bool HasScanIndex(CollectionDefinition definition)
    {
        for (var i = 0; i < definition.Indexes.Count; i++)
        {
            if (string.Equals(definition.Indexes[i].Name, AppQueueFormat.ScanIndex, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<ActiveLeaseOutcome> LoadActiveLeaseAsync(
        DocumentEngine engine,
        string engineKey,
        string queue,
        string? tenant,
        string id,
        string lease,
        CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(engineKey, AppQueueFormat.Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (found is not StoredDocument doc)
        {
            return found switch
            {
                DocumentNotFound or CollectionNotFound => new AppQueueLeaseLost(id),
                EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
                StorageFailure storage => AppDataAccess.MapStorage(storage),
                StoredDocument => HostFailure.Internal(),
            };
        }

        var nowMs = NowMs();
        if (!AppQueueRecord.TryRead(doc, out var record)
            || !string.Equals(record.Queue, queue, StringComparison.Ordinal)
            || (tenant is not null && !string.Equals(record.Tenant, tenant, StringComparison.Ordinal))
            || !string.Equals(record.State, AppQueueFormat.Leased, StringComparison.Ordinal)
            || !string.Equals(record.LeaseId, lease, StringComparison.Ordinal)
            || record.VisibleAtMs <= nowMs)
        {
            return new AppQueueLeaseLost(id);
        }

        return new ActiveQueueLease(record, nowMs);
    }

    private static ValueTask<ConditionalWriteOutcome> WriteDeadLetterAsync(
        DocumentEngine engine,
        string engineKey,
        AppQueueRecord record,
        long nowMs,
        string reason,
        string? error,
        CancellationToken cancellationToken)
    {
        var patch = new JsonObject
        {
            [AppQueueFormat.State] = AppQueueFormat.Dead,
            [AppQueueFormat.DeadReason] = reason,
            [AppQueueFormat.FinishedAt] = nowMs,
            [AppQueueFormat.UnsetKey] = new JsonArray(AppQueueFormat.LeaseOwner, AppQueueFormat.LeaseId),
        };
        if (error is not null)
        {
            patch[AppQueueFormat.LastError] = AppQueueFormat.TruncateError(error);
        }

        return engine.UpdateDocumentConditionalAsync(
            engineKey,
            AppQueueFormat.Collection,
            record.Id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(record.Version),
            cancellationToken);
    }

    private static AppDataWriteResult HandleLeaseMiss<TOutcome>(
        ActiveLeaseOutcome loaded,
        Func<AppQueueLeaseLost, TOutcome> fromLost,
        Func<HostFailure, TOutcome> fromFailure,
        out TOutcome? captured)
        where TOutcome : struct
    {
        var (result, value) = loaded switch
        {
            AppQueueLeaseLost lost => (AppDataWriteResult.Ok(AppDataAccess.NullJsonElement(), rowsWritten: 0, bytesOut: 0, operations: 0), fromLost(lost)),
            HostFailure failure => (AppDataWriteResult.Failed(failure), fromFailure(failure)),
            ActiveQueueLease => (AppDataWriteResult.Failed(HostFailure.Internal()), fromFailure(HostFailure.Internal())),
        };
        captured = value;
        return result;
    }

    private static AppDataWriteResult FinishConditionalWrite<TOutcome>(
        ConditionalWriteOutcome outcome,
        string id,
        Func<StoredDocument, TOutcome> onOk,
        Func<AppQueueLeaseLost, TOutcome> onLost,
        Func<HostFailure, TOutcome> onFailure,
        out TOutcome? captured)
        where TOutcome : struct
    {
        var (result, value) = outcome switch
        {
            StoredDocument saved => (
                AppDataWriteResult.Ok(
                    AppDataAccess.NullJsonElement(),
                    rowsWritten: 1,
                    bytesOut: 0,
                    purges: [AppDataPurgeTarget.Document(AppQueueFormat.Collection, id)]),
                onOk(saved)),
            PreconditionFailed or DocumentNotFound or CollectionNotFound => (
                AppDataWriteResult.Ok(AppDataAccess.NullJsonElement(), rowsWritten: 0, bytesOut: 0, operations: 0),
                onLost(new AppQueueLeaseLost(id))),
            EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure =>
                FailWrite(MapConditionalFailure(outcome), onFailure),
        };
        captured = value;
        return result;
    }

    private static (AppDataWriteResult, TOutcome) FailWrite<TOutcome>(HostFailure failure, Func<HostFailure, TOutcome> wrap) =>
        (AppDataWriteResult.Failed(failure), wrap(failure));

    private static AppDataWriteResult FinishConditionalDelete(
        ConditionalDeleteOutcome outcome,
        string id,
        out AppQueueAckOutcome? captured)
    {
        var (result, value) = outcome switch
        {
            DocumentDeleted => (
                AppDataWriteResult.Ok(
                    AppDataAccess.NullJsonElement(),
                    rowsWritten: 1,
                    bytesOut: 0,
                    purges: [AppDataPurgeTarget.Document(AppQueueFormat.Collection, id)]),
                (AppQueueAckOutcome)new AppQueueAcked(id, Retained: false)),
            PreconditionFailed or DocumentNotFound or CollectionNotFound => (
                AppDataWriteResult.Ok(AppDataAccess.NullJsonElement(), rowsWritten: 0, bytesOut: 0, operations: 0),
                (AppQueueAckOutcome)new AppQueueLeaseLost(id)),
            EngineValidationFailure invalid => FailDelete(AppDataAccess.MapValidation(invalid)),
            ForeignKeyFailure foreign => FailDelete(AppDataAccess.MapForeignKey(foreign)),
            StorageFailure storage => FailDelete(AppDataAccess.MapStorage(storage)),
        };
        captured = value;
        return result;
    }

    private static (AppDataWriteResult, AppQueueAckOutcome) FailDelete(HostFailure failure) =>
        (AppDataWriteResult.Failed(failure), failure);

    private static HostFailure MapWriteFailure(WriteDocumentOutcome outcome) => outcome switch
    {
        UniqueConstraintFailure unique => AppDataAccess.MapUnique(unique),
        DocumentNotFound missing => AppDataAccess.MapDocumentNotFound(missing),
        CollectionNotFound missing => AppDataAccess.MapCollectionNotFound(missing),
        EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
        ForeignKeyFailure foreign => AppDataAccess.MapForeignKey(foreign),
        StorageFailure storage => AppDataAccess.MapStorage(storage),
        StoredDocument => HostFailure.Internal(),
    };

    private static HostFailure MapConditionalFailure(ConditionalWriteOutcome outcome) => outcome switch
    {
        EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
        UniqueConstraintFailure unique => AppDataAccess.MapUnique(unique),
        ForeignKeyFailure foreign => AppDataAccess.MapForeignKey(foreign),
        StorageFailure storage => AppDataAccess.MapStorage(storage),
        PreconditionFailed failed => AppDataAccess.MapPrecondition(failed),
        DocumentNotFound missing => AppDataAccess.MapDocumentNotFound(missing),
        CollectionNotFound missing => AppDataAccess.MapCollectionNotFound(missing),
        StoredDocument => HostFailure.Internal(),
    };

    private static bool ValidateSettlementInput(string queue, string? tenant, string id, string lease, out HostFailure? error)
    {
        if (!AppQueueFormat.IsValidQueueName(queue))
        {
            error = HostFailure.Invalid($"Queue name must be 1 to {AppQueueFormat.MaxNameLength} valid characters.");
            return false;
        }

        if (tenant is not null && !AppQueueFormat.IsValidTenant(tenant))
        {
            error = HostFailure.Invalid("Queue tenant is invalid.");
            return false;
        }

        if (!Identifiers.IsValidDocumentId(id))
        {
            error = HostFailure.Invalid("Message id is invalid.");
            return false;
        }

        if (string.IsNullOrEmpty(lease) || lease.Length > 128)
        {
            error = HostFailure.Invalid("Lease token is invalid.");
            return false;
        }

        error = null;
        return true;
    }

    private TimeSpan Backoff(int attempt)
    {
        var baseTicks = _options.RetryBaseDelay.Ticks;
        var maxTicks = _options.RetryMaxDelay.Ticks;
        if (baseTicks <= 0)
        {
            return TimeSpan.Zero;
        }

        var exponent = Math.Clamp(attempt - 1, 0, 30);
        return baseTicks > maxTicks >> exponent ? _options.RetryMaxDelay : TimeSpan.FromTicks(baseTicks << exponent);
    }
}
