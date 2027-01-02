using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppJobStore
{
    internal ILogger<AppJobStore>? Logger { get; set; } = logger;
    public async ValueTask<AppJobClaimOutcome> ClaimAsync(
        int maxJobs,
        TimeSpan? leaseDuration = null,
        AppKey? app = null,
        CancellationToken cancellationToken = default)
    {
        if (maxJobs < 1 || maxJobs > 100)
        {
            return HostFailure.Invalid("maxJobs must be between 1 and 100.");
        }

        var lease = leaseDuration ?? _options.DefaultLeaseDuration;
        if (lease < TimeSpan.FromSeconds(1))
        {
            return HostFailure.Invalid("Lease duration must be at least 1 second.");
        }

        var claimed = new List<AppJobRecord>(maxJobs);
        var limit = Math.Max(_options.ScanLimit, maxJobs);
        for (var round = 0; round < MaxScanRounds && claimed.Count < maxJobs; round++)
        {
            var now = NowMs();
            var scanned = await engine.QueryAsync(database.DatabaseKey, Collection, ScanRequest(now, limit, app), cancellationToken)
                .ConfigureAwait(false);
            if (scanned is not QueryResponse page)
            {
                if (claimed.Count > 0)
                {
                    return new AppJobClaimBatch(claimed);
                }

                return scanned switch
                {
                    EngineValidationFailure => HostFailure.Invalid("Job scan failed."),
                    CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
                    QueryResponse => HostFailure.Internal(),
                };
            }

            if (page.Items.Count == 0)
            {
                break;
            }

            var start = page.Items.Count > 1 ? Random.Shared.Next(page.Items.Count) : 0;
            for (var i = 0; i < page.Items.Count && claimed.Count < maxJobs; i++)
            {
                var item = page.Items[(start + i) % page.Items.Count];
                if (!TryRead(item, out var record))
                {
                    continue;
                }

                if (app is not null && !OwnedBy(record, app))
                {
                    continue;
                }

                if (record.State == AppJobStates.Running && record.LeaseUntil is { } until && until.ToUnixTimeMilliseconds() > now)
                {
                    continue;
                }

                var outcome = await TryClaimRecordAsync(record, now, lease, cancellationToken).ConfigureAwait(false);
                switch (outcome)
                {
                    case AppJobRecord leased:
                        claimed.Add(leased);
                        break;
                    case ClaimSkip:
                        break;
                    case HostFailure failure:
                        return claimed.Count > 0 ? new AppJobClaimBatch(claimed) : failure;
                }
            }

            if (page.Items.Count < limit)
            {
                break;
            }
        }

        MaybePruneTerminal(cancellationToken);
        return new AppJobClaimBatch(claimed);
    }

    public async ValueTask<int> PruneTerminalAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var succeededCutoffMs = (now - SucceededRetention).ToUnixTimeMilliseconds();
        var failedCutoffMs = (now - FailedRetention).ToUnixTimeMilliseconds();

        var succeededFilter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "state", SucceededState),
                new FilterNode(FilterOperator.IsNull, "dedupe"),
                new FilterNode(FilterOperator.Lt, "finished_at", JsonSerializer.SerializeToElement(succeededCutoffMs)),
            ]);

        var removed = await PruneByFilterAsync(succeededFilter, PruneBatchLimit, cancellationToken).ConfigureAwait(false);
        if (removed >= PruneBatchLimit)
        {
            return removed;
        }

        var failedFilter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.In, "state", FailedOrCancelledStates),
                new FilterNode(FilterOperator.IsNull, "dedupe"),
                new FilterNode(FilterOperator.Lt, "finished_at", JsonSerializer.SerializeToElement(failedCutoffMs)),
            ]);

        removed += await PruneByFilterAsync(failedFilter, PruneBatchLimit - removed, cancellationToken).ConfigureAwait(false);
        return removed;
    }

    private async ValueTask<int> PruneByFilterAsync(FilterNode filter, int maxRows, CancellationToken cancellationToken)
    {
        var deletedTotal = 0;
        var selectIds = new[] { "id" };
        while (deletedTotal < maxRows)
        {
            var limit = Math.Min(PruneChunkSize, maxRows - deletedTotal);
            var scanned = await engine.QueryAsync(
                database.DatabaseKey,
                Collection,
                new QueryRequest(Where: filter, Select: selectIds, Limit: limit, IncludeTotal: false),
                cancellationToken).ConfigureAwait(false);
            if (scanned is not QueryResponse { Items: { Count: > 0 } items })
            {
                break;
            }

            var ids = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                ids[i] = items[i].Id;
            }

            var bulkWhere = new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids));
            var deleted = await engine.DeleteManyAsync(
                database.DatabaseKey,
                Collection,
                new BulkDeleteRequest(bulkWhere),
                cancellationToken).ConfigureAwait(false);
            var affected = deleted switch
            {
                BulkWriteResponse response => response.Affected,
                BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => -1,
            };
            if (affected <= 0)
            {
                break;
            }

            deletedTotal += affected;
            if (items.Count < limit)
            {
                break;
            }
        }

        return deletedTotal;
    }

    private void MaybePruneTerminal(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var nowMs = NowMs();
        var nextMs = Volatile.Read(ref _nextPruneAtMs);
        if (nextMs == 0)
        {
            Interlocked.CompareExchange(ref _nextPruneAtMs, nowMs + (long)PruneInterval.TotalMilliseconds, 0);
            return;
        }

        if (nowMs < nextMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0)
        {
            return;
        }

        Volatile.Write(ref _nextPruneAtMs, nowMs + (long)PruneInterval.TotalMilliseconds);
        _ = Task.Run(async () =>
        {
            try
            {
                _ = await PruneTerminalAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (Logger is { } logger)
                {
                    LogPruneFailed(logger, ex);
                }
            }
            finally
            {
                Volatile.Write(ref _pruning, 0);
            }
        }, CancellationToken.None);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pruning terminal hosted app jobs failed.")]
    private static partial void LogPruneFailed(ILogger logger, Exception exception);

    public async ValueTask<AppJobCompleteOutcome> CompleteAsync(
        string id,
        string leaseToken,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken))
        {
            return HostFailure.Invalid("Job id and lease token are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveJobLease active)
        {
            return loaded switch
            {
                AppJobLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveJobLease => HostFailure.Internal(),
            };
        }

        var patch = new JsonObject
        {
            ["state"] = AppJobStates.Succeeded,
            ["lease_token"] = null,
            ["lease_until"] = null,
            ["finished_at"] = active.NowMs,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Record.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppJobCompleted(id),
            PreconditionFailed or DocumentNotFound => new AppJobLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Job completion is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    public async ValueTask<AppJobFailOutcome> FailAsync(
        string id,
        string leaseToken,
        string? error = null,
        TimeSpan? retryDelay = null,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken))
        {
            return HostFailure.Invalid("Job id and lease token are required.");
        }

        if (retryDelay is { } explicitDelay && explicitDelay < TimeSpan.Zero)
        {
            return HostFailure.Invalid("Retry delay cannot be negative.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveJobLease active)
        {
            return loaded switch
            {
                AppJobLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveJobLease => HostFailure.Internal(),
            };
        }

        var truncated = error is null ? active.Record.LastError : AppQueueFormat.TruncateError(error);
        var exhausted = active.Record.Attempts >= active.Record.MaxAttempts;
        var nextDueMs = exhausted
            ? active.Record.DueAt.ToUnixTimeMilliseconds()
            : active.NowMs + AppQueueFormat.CeilMilliseconds(retryDelay ?? Backoff(active.Record.Attempts));

        var patch = new JsonObject
        {
            ["state"] = exhausted ? AppJobStates.Failed : AppJobStates.Scheduled,
            ["due_at"] = nextDueMs,
            ["lease_token"] = null,
            ["lease_until"] = null,
            ["last_error"] = truncated,
            ["finished_at"] = exhausted ? active.NowMs : null,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Record.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument when exhausted => new AppJobFailed(id, active.Record.Attempts, truncated),
            StoredDocument => new AppJobRetryScheduled(id, active.Record.Attempts, DateTimeOffset.FromUnixTimeMilliseconds(nextDueMs)),
            PreconditionFailed or DocumentNotFound => new AppJobLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Job failure update is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    public async ValueTask<AppJobFailOutcome> FailPermanentlyAsync(
        string id,
        string leaseToken,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken))
        {
            return HostFailure.Invalid("Job id and lease token are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveJobLease active)
        {
            return loaded switch
            {
                AppJobLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveJobLease => HostFailure.Internal(),
            };
        }

        var truncated = error is null ? active.Record.LastError : AppQueueFormat.TruncateError(error);
        var patch = new JsonObject
        {
            ["state"] = AppJobStates.Failed,
            ["lease_token"] = null,
            ["lease_until"] = null,
            ["last_error"] = truncated,
            ["finished_at"] = active.NowMs,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Record.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppJobFailed(id, active.Record.Attempts, truncated),
            PreconditionFailed or DocumentNotFound => new AppJobLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Job failure update is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    public async ValueTask<AppJobExtendOutcome> ExtendLeaseAsync(
        string id,
        string leaseToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken) || leaseDuration < TimeSpan.FromSeconds(1))
        {
            return HostFailure.Invalid("Job id, lease token, and a lease duration of at least 1 second are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveJobLease active)
        {
            return loaded switch
            {
                AppJobLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveJobLease => HostFailure.Internal(),
            };
        }

        var leaseUntilMs = active.NowMs + AppQueueFormat.CeilMilliseconds(leaseDuration);
        var patch = new JsonObject
        {
            ["due_at"] = leaseUntilMs,
            ["lease_until"] = leaseUntilMs,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Record.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppJobExtended(id, leaseToken, DateTimeOffset.FromUnixTimeMilliseconds(leaseUntilMs)),
            PreconditionFailed or DocumentNotFound => new AppJobLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Job lease extension is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    private async ValueTask<SingleClaimOutcome> TryClaimRecordAsync(
        AppJobRecord record,
        long nowMs,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (record.Attempts >= record.MaxAttempts)
        {
            var deadPatch = new JsonObject
            {
                ["state"] = AppJobStates.Failed,
                ["lease_token"] = null,
                ["lease_until"] = null,
                ["finished_at"] = nowMs,
                ["last_error"] = record.LastError ?? "Job lease expired after max attempts.",
            };

            var marked = await engine.UpdateDocumentConditionalAsync(
                database.DatabaseKey,
                Collection,
                record.Id,
                JsonSerializer.SerializeToElement(deadPatch),
                partial: true,
                FormatVersion(record.UpdatedAt),
                cancellationToken).ConfigureAwait(false);

            return marked switch
            {
                StoredDocument or PreconditionFailed or DocumentNotFound => new ClaimSkip(),
                EngineValidationFailure => HostFailure.Invalid("Job state is invalid."),
                UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                    HostFailure.Unavailable("Job storage is unavailable."),
            };
        }

        var leaseToken = AppQueueFormat.NewLeaseToken();
        var leaseUntilMs = nowMs + AppQueueFormat.CeilMilliseconds(lease);
        var patch = new JsonObject
        {
            ["state"] = AppJobStates.Running,
            ["attempts"] = record.Attempts + 1,
            ["due_at"] = leaseUntilMs,
            ["lease_token"] = leaseToken,
            ["lease_until"] = leaseUntilMs,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            record.Id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(record.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument saved when TryRead(saved, out var next) => next,
            StoredDocument => HostFailure.Internal(),
            PreconditionFailed or DocumentNotFound => new ClaimSkip(),
            EngineValidationFailure => HostFailure.Invalid("Job claim is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    private async ValueTask<LoadLeaseOutcome> LoadActiveLeaseAsync(string id, string leaseToken, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (found is not StoredDocument doc)
        {
            return found switch
            {
                DocumentNotFound => new AppJobLeaseLost(id),
                EngineValidationFailure => HostFailure.Invalid("Job id is invalid."),
                CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
                StoredDocument => HostFailure.Internal(),
            };
        }

        var now = NowMs();
        if (!TryRead(doc, out var record)
            || record.State != AppJobStates.Running
            || !string.Equals(record.LeaseToken, leaseToken, StringComparison.Ordinal)
            || record.LeaseUntil is not { } until
            || until.ToUnixTimeMilliseconds() <= now)
        {
            return new AppJobLeaseLost(id);
        }

        return new ActiveJobLease(record, now);
    }

    private static QueryRequest ScanRequest(long nowMs, int limit, AppKey? app)
    {
        List<FilterNode> filters =
        [
            new FilterNode(FilterOperator.In, "state", PendingStates),
            new FilterNode(FilterOperator.Lte, "due_at", JsonSerializer.SerializeToElement(nowMs)),
        ];
        if (app is not null)
        {
            filters.Add(new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(app.Id)));
        }

        return new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: filters),
            Sort: [new SortSpec("due_at", SortDirection.Asc)],
            Limit: limit,
            IncludeTotal: false);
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

    private static bool TryRead(StoredDocument doc, out AppJobRecord record)
    {
        var data = doc.Data;
        if (!TryString(data, "project_id", out var projectId)
            || !TryString(data, "app_id", out var appId)
            || !TryString(data, "export", out var export)
            || !TryLong(data, "due_at", out var dueAt)
            || !TryString(data, "state", out var state)
            || !TryInt(data, "attempts", out var attempts)
            || !TryInt(data, "max_attempts", out var maxAttempts))
        {
            record = default!;
            return false;
        }

        var payload = data.TryGetValue("payload", out var element) ? element.Clone() : JsonSerializer.SerializeToElement<object?>(null);
        record = new AppJobRecord(
            doc.Id,
            projectId,
            appId,
            export,
            payload,
            DateTimeOffset.FromUnixTimeMilliseconds(dueAt),
            state,
            attempts,
            maxAttempts,
            OptionalString(data, "lease_token"),
            TryLong(data, "lease_until", out var leaseUntil) ? DateTimeOffset.FromUnixTimeMilliseconds(leaseUntil) : null,
            OptionalString(data, "dedupe"),
            OptionalString(data, "last_error"),
            doc.CreatedAt,
            doc.UpdatedAt,
            TryLong(data, "finished_at", out var finishedAt) ? DateTimeOffset.FromUnixTimeMilliseconds(finishedAt) : null,
            OptionalString(data, "tenant_id"),
            OptionalString(data, "traceparent"));
        return true;
    }

    private static bool TryString(IReadOnlyDictionary<string, JsonElement> data, string name, out string value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string? OptionalString(IReadOnlyDictionary<string, JsonElement> data, string name) =>
        TryString(data, name, out var value) ? value : null;

    private static bool TryInt(IReadOnlyDictionary<string, JsonElement> data, string name, out int value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryLong(IReadOnlyDictionary<string, JsonElement> data, string name, out long value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
