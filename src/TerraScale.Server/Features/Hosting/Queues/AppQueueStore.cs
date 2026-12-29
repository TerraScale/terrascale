using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppQueueStore(AppDataAccess dataAccess, TimeProvider time, AppQueueOptions? options = null)
{
    private const int MaxScanRounds = 8;
    private const int MaxEnqueueAttempts = 3;
    private const int EnsureStripeCount = 64;

    private static readonly JsonElement ActiveStates = JsonSerializer.SerializeToElement(
        new[] { AppQueueFormat.Ready, AppQueueFormat.Leased });

    private readonly AppQueueOptions _options = options ?? new AppQueueOptions();
    private readonly ConcurrentDictionary<string, byte> _ensured = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _ensureStripes = CreateStripes();

    public async ValueTask<AppQueueSendOutcome> SendAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        JsonElement payload,
        TimeSpan delay = default,
        string? dedupeKey = null,
        string tenant = "",
        int? maxAttempts = null,
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!AppQueueFormat.IsValidQueueName(queue))
        {
            return HostFailure.Invalid($"Queue name must be 1 to {AppQueueFormat.MaxNameLength} valid characters.");
        }

        if (!AppQueueFormat.IsValidTenant(tenant))
        {
            return HostFailure.Invalid("Queue tenant is invalid.");
        }

        if (dedupeKey is not null && !AppQueueFormat.IsValidKey(dedupeKey))
        {
            return HostFailure.Invalid($"Dedupe key must be 1 to {AppQueueFormat.MaxKeyLength} characters without newlines.");
        }

        if (delay < TimeSpan.Zero || delay > TimeSpan.FromSeconds(AppQueueFormat.MaxDelaySeconds))
        {
            return HostFailure.Invalid($"Delay must be between 0 and {AppQueueFormat.MaxDelaySeconds} seconds.");
        }

        var attemptsLimit = maxAttempts ?? _options.DefaultMaxAttempts;
        if (attemptsLimit < 1 || attemptsLimit > 100)
        {
            return HostFailure.Invalid("maxAttempts must be between 1 and 100.");
        }

        var explicitId = dedupeKey is null ? null : AppQueueFormat.DocumentIdFor(tenant, queue, dedupeKey);
        var traceparent = AppTraceRecorder.OutboundTraceparent(invocation);
        AppQueueSendOutcome? captured = null;

        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                if (await EnsureCollectionAsync(ctx.Engine, ctx.Target.EngineKey, ct).ConfigureAwait(false) is { } ensureFailure)
                {
                    captured = ensureFailure;
                    return AppDataWriteResult.Failed(ensureFailure);
                }

                for (var attempt = 0; attempt < MaxEnqueueAttempts; attempt++)
                {
                    var nowMs = NowMs();
                    var visibleAtMs = nowMs + AppQueueFormat.CeilMilliseconds(delay);
                    var doc = new JsonObject
                    {
                        [AppQueueFormat.Format] = AppQueueFormat.Version,
                        [AppQueueFormat.Tenant] = tenant,
                        [AppQueueFormat.Queue] = queue,
                        [AppQueueFormat.Key] = dedupeKey,
                        [AppQueueFormat.State] = AppQueueFormat.Ready,
                        [AppQueueFormat.Payload] = payload.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(payload.GetRawText()),
                        [AppQueueFormat.Attempts] = 0,
                        [AppQueueFormat.MaxAttempts] = attemptsLimit,
                        [AppQueueFormat.EnqueuedAt] = nowMs,
                        [AppQueueFormat.VisibleAt] = visibleAtMs,
                    };
                    if (!string.IsNullOrEmpty(traceparent))
                    {
                        doc[AppQueueFormat.Traceparent] = traceparent;
                    }

                    var inserted = await ctx.Engine.InsertDocumentAsync(
                        ctx.Target.EngineKey,
                        AppQueueFormat.Collection,
                        JsonSerializer.SerializeToElement(doc),
                        explicitId,
                        ct).ConfigureAwait(false);

                    switch (inserted)
                    {
                        case StoredDocument saved:
                            captured = new AppQueueEnqueued(saved.Id, dedupeKey, FromMs(visibleAtMs));
                            return AppDataWriteResult.Ok(
                                AppDataAccess.NullJsonElement(),
                                rowsWritten: 1,
                                bytesOut: 0,
                                purges: [AppDataPurgeTarget.Created(AppQueueFormat.Collection)]);
                        case CollectionNotFound:
                            _ensured.TryRemove(ctx.Target.EngineKey, out _);
                            if (await EnsureCollectionAsync(ctx.Engine, ctx.Target.EngineKey, ct).ConfigureAwait(false) is { } recreateFailure)
                            {
                                captured = recreateFailure;
                                return AppDataWriteResult.Failed(recreateFailure);
                            }

                            continue;
                        case UniqueConstraintFailure when explicitId is not null && dedupeKey is not null:
                            var dup = await ReadDuplicateAsync(ctx.Engine, ctx.Target.EngineKey, explicitId, tenant, queue, dedupeKey, ct)
                                .ConfigureAwait(false);
                            if (dup is DuplicateVanished)
                            {
                                continue;
                            }

                            if (dup is AppQueueDuplicate duplicate)
                            {
                                captured = duplicate;
                                return AppDataWriteResult.Ok(AppDataAccess.NullJsonElement(), rowsWritten: 0, bytesOut: 0, operations: 1);
                            }

                            var dupFailure = dup switch
                            {
                                HostFailure failure => failure,
                                AppQueueDuplicate or DuplicateVanished => HostFailure.Internal(),
                            };
                            captured = dupFailure;
                            return AppDataWriteResult.Failed(dupFailure);
                        case UniqueConstraintFailure or DocumentNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure:
                            var fail = MapWriteFailure(inserted);
                            captured = fail;
                            return AppDataWriteResult.Failed(fail);
                    }
                }

                var exhausted = HostFailure.Conflict("The queue message changed concurrently while enqueueing.");
                captured = exhausted;
                return AppDataWriteResult.Failed(exhausted);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    public async ValueTask<AppQueueReceiveOutcome> ReceiveAsync(
        AppInvocation invocation,
        string? bindingName,
        string queue,
        int maxMessages = 1,
        TimeSpan? leaseDuration = null,
        string? tenant = "",
        long bytesIn = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!AppQueueFormat.IsValidQueueName(queue))
        {
            return HostFailure.Invalid($"Queue name must be 1 to {AppQueueFormat.MaxNameLength} valid characters.");
        }

        if (tenant is not null && !AppQueueFormat.IsValidTenant(tenant))
        {
            return HostFailure.Invalid("Queue tenant is invalid.");
        }

        if (maxMessages < 1 || maxMessages > AppQueueFormat.MaxReceiveBatch)
        {
            return HostFailure.Invalid($"max must be between 1 and {AppQueueFormat.MaxReceiveBatch}.");
        }

        var lease = leaseDuration ?? _options.DefaultVisibilityTimeout;
        if (lease < TimeSpan.FromSeconds(1) || lease > TimeSpan.FromSeconds(AppQueueFormat.MaxLeaseSeconds))
        {
            return HostFailure.Invalid($"leaseSeconds must be between 1 and {AppQueueFormat.MaxLeaseSeconds}.");
        }

        AppQueueReceiveOutcome? captured = null;
        var call = await dataAccess.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, Collection: AppQueueFormat.Collection),
            async (ctx, ct) =>
            {
                if (await EnsureCollectionAsync(ctx.Engine, ctx.Target.EngineKey, ct).ConfigureAwait(false) is { } ensureFailure)
                {
                    captured = ensureFailure;
                    return AppDataWriteResult.Failed(ensureFailure);
                }

                var leased = new List<AppQueueMessage>(maxMessages);
                var purges = new List<AppDataPurgeTarget>(maxMessages);
                var limit = Math.Clamp(Math.Max(_options.ScanLimit, maxMessages * 2), maxMessages, 256);
                var reservedInLoop = 0;

                for (var round = 0; round < MaxScanRounds && leased.Count < maxMessages; round++)
                {
                    var nowMs = NowMs();
                    var scanned = await ctx.Engine.QueryAsync(
                        ctx.Target.EngineKey,
                        AppQueueFormat.Collection,
                        ScanRequest(tenant, queue, nowMs, limit),
                        ct).ConfigureAwait(false);

                    if (scanned is CollectionNotFound)
                    {
                        _ensured.TryRemove(ctx.Target.EngineKey, out _);
                        if (await EnsureCollectionAsync(ctx.Engine, ctx.Target.EngineKey, ct).ConfigureAwait(false) is { } recreateFailure)
                        {
                            captured = recreateFailure;
                            return AppDataWriteResult.Failed(recreateFailure);
                        }

                        break;
                    }

                    if (scanned is not QueryResponse page)
                    {
                        if (leased.Count > 0)
                        {
                            break;
                        }

                        var scanFailure = scanned switch
                        {
                            EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
                            StorageFailure storage => AppDataAccess.MapStorage(storage),
                            CollectionNotFound or QueryResponse => HostFailure.Internal(),
                        };
                        captured = scanFailure;
                        return AppDataWriteResult.Failed(scanFailure);
                    }

                    if (page.Items.Count == 0)
                    {
                        break;
                    }

                    var start = page.Items.Count > 1 ? Random.Shared.Next(page.Items.Count) : 0;
                    for (var i = 0; i < page.Items.Count && leased.Count < maxMessages; i++)
                    {
                        var candidate = page.Items[(start + i) % page.Items.Count];
                        if (!AppQueueRecord.TryRead(candidate, out var record)
                            || !string.Equals(record.Queue, queue, StringComparison.Ordinal)
                            || (tenant is not null && !string.Equals(record.Tenant, tenant, StringComparison.Ordinal))
                            || record.VisibleAtMs > nowMs
                            || record.State is not (AppQueueFormat.Ready or AppQueueFormat.Leased))
                        {
                            continue;
                        }

                        if (reservedInLoop <= leased.Count)
                        {
                            if (!ctx.Batch.TryReserve(1))
                            {
                                if (leased.Count > 0)
                                {
                                    break;
                                }

                                var quotaFailure = ctx.Batch.ExceededFailure();
                                captured = quotaFailure;
                                return AppDataWriteResult.Failed(quotaFailure);
                            }

                            reservedInLoop++;
                        }

                        var claimed = await ClaimCandidateAsync(ctx.Engine, ctx.Target.EngineKey, record, nowMs, lease, ct)
                            .ConfigureAwait(false);
                        switch (claimed)
                        {
                            case AppQueueMessage msg:
                                ctx.Batch.Commit(1);
                                leased.Add(msg);
                                purges.Add(AppDataPurgeTarget.Document(AppQueueFormat.Collection, msg.Id));
                                break;
                            case ClaimDeadLettered dead:
                                purges.Add(AppDataPurgeTarget.Document(AppQueueFormat.Collection, dead.Id));
                                break;
                            case ClaimSkipped:
                                break;
                            case HostFailure failure:
                                if (leased.Count > 0)
                                {
                                    captured = new AppQueueBatch(leased);
                                    return AppDataWriteResult.Ok(
                                        AppDataAccess.NullJsonElement(),
                                        rowsWritten: leased.Count,
                                        bytesOut: 0,
                                        purges: purges,
                                        operations: leased.Count);
                                }

                                captured = failure;
                                return AppDataWriteResult.Failed(failure);
                        }
                    }

                    if (page.Items.Count < limit)
                    {
                        break;
                    }
                }

                captured = new AppQueueBatch(leased);
                return AppDataWriteResult.Ok(
                    AppDataAccess.NullJsonElement(),
                    rowsWritten: leased.Count,
                    bytesOut: 0,
                    purges: purges.Count > 0 ? purges : null,
                    operations: leased.Count);
            },
            cancellationToken).ConfigureAwait(false);

        return call switch
        {
            HostAnswer => captured ?? HostFailure.Internal(),
            HostFailure failure => failure,
        };
    }

    private readonly record struct DuplicateVanished;
    private readonly union DuplicateCheckOutcome(AppQueueDuplicate, DuplicateVanished, HostFailure);
    private readonly record struct ClaimSkipped;
    private readonly record struct ClaimDeadLettered(string Id);
    private readonly union ClaimCandidateOutcome(AppQueueMessage, ClaimDeadLettered, ClaimSkipped, HostFailure);
    private readonly record struct ActiveQueueLease(AppQueueRecord Record, long NowMs);
    private readonly union ActiveLeaseOutcome(ActiveQueueLease, AppQueueLeaseLost, HostFailure);

    private async ValueTask<ClaimCandidateOutcome> ClaimCandidateAsync(
        DocumentEngine engine,
        string engineKey,
        AppQueueRecord record,
        long nowMs,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (record.Attempts >= record.MaxAttempts)
        {
            var dead = await WriteDeadLetterAsync(
                engine,
                engineKey,
                record,
                nowMs,
                AppQueueFormat.ReasonMaxAttempts,
                record.LastError,
                cancellationToken).ConfigureAwait(false);

            return dead switch
            {
                StoredDocument => new ClaimDeadLettered(record.Id),
                PreconditionFailed or DocumentNotFound or CollectionNotFound => new ClaimSkipped(),
                EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure =>
                    MapConditionalFailure(dead),
            };
        }

        var expiresAtMs = nowMs + AppQueueFormat.CeilMilliseconds(lease);
        var leaseId = AppQueueFormat.NewLeaseToken();
        var patch = new JsonObject
        {
            [AppQueueFormat.State] = AppQueueFormat.Leased,
            [AppQueueFormat.Attempts] = record.Attempts + 1,
            [AppQueueFormat.VisibleAt] = expiresAtMs,
            [AppQueueFormat.LeaseOwner] = _options.ConsumerId,
            [AppQueueFormat.LeaseId] = leaseId,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            engineKey,
            AppQueueFormat.Collection,
            record.Id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(record.Version),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument saved => new AppQueueMessage(
                record.Id,
                record.Tenant,
                record.Queue,
                record.Key,
                record.Payload,
                record.Attempts + 1,
                record.MaxAttempts,
                FromMs(record.EnqueuedAtMs),
                FromMs(expiresAtMs),
                leaseId,
                saved.UpdatedAt,
                record.LastError,
                record.Traceparent),
            PreconditionFailed or DocumentNotFound or CollectionNotFound => new ClaimSkipped(),
            EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure =>
                MapConditionalFailure(updated),
        };
    }

    private static async ValueTask<DuplicateCheckOutcome> ReadDuplicateAsync(
        DocumentEngine engine,
        string engineKey,
        string id,
        string tenant,
        string queue,
        string dedupeKey,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(engineKey, AppQueueFormat.Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return existing switch
        {
            StoredDocument doc when AppQueueRecord.TryRead(doc, out var record)
                && string.Equals(record.Tenant, tenant, StringComparison.Ordinal)
                && string.Equals(record.Queue, queue, StringComparison.Ordinal)
                && string.Equals(record.Key, dedupeKey, StringComparison.Ordinal) =>
                new AppQueueDuplicate(id, dedupeKey, record.State, record.Attempts),
            StoredDocument => HostFailure.Conflict("The dedupe key conflicts with an existing document."),
            DocumentNotFound or CollectionNotFound => new DuplicateVanished(),
            EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
            StorageFailure storage => AppDataAccess.MapStorage(storage),
        };
    }

    private static QueryRequest ScanRequest(string? tenant, string queue, long nowMs, int limit)
    {
        List<FilterNode> filters = new(4);
        if (tenant is not null)
        {
            filters.Add(new FilterNode(FilterOperator.Eq, AppQueueFormat.Tenant, JsonSerializer.SerializeToElement(tenant)));
        }

        filters.Add(new FilterNode(FilterOperator.Eq, AppQueueFormat.Queue, JsonSerializer.SerializeToElement(queue)));
        filters.Add(new FilterNode(FilterOperator.In, AppQueueFormat.State, ActiveStates));
        filters.Add(new FilterNode(FilterOperator.Lte, AppQueueFormat.VisibleAt, JsonSerializer.SerializeToElement(nowMs)));

        return new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: filters),
            Sort: [new SortSpec(AppQueueFormat.VisibleAt, SortDirection.Asc)],
            Limit: limit,
            IncludeTotal: false);
    }

    private long NowMs() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private static string FormatVersion(DateTimeOffset updatedAt) =>
        updatedAt.ToString("O", CultureInfo.InvariantCulture);

    private SemaphoreSlim EnsureStripe(string engineKey) =>
        _ensureStripes[(uint)StringComparer.Ordinal.GetHashCode(engineKey) % EnsureStripeCount];

    private static SemaphoreSlim[] CreateStripes()
    {
        var stripes = new SemaphoreSlim[EnsureStripeCount];
        for (var i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new SemaphoreSlim(1, 1);
        }

        return stripes;
    }
}
