using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppTickStore
{
    public async ValueTask<AppTickRecoverOutcome> RecoverExpiredAsync(
        int maxTicks,
        TimeSpan leaseDuration,
        string owner,
        int maxAttempts = DefaultMaxAttempts,
        CancellationToken cancellationToken = default)
    {
        if (maxTicks < 1 || maxTicks > 100 || leaseDuration < TimeSpan.FromSeconds(1) || string.IsNullOrWhiteSpace(owner) || owner.Length > 128)
        {
            return HostFailure.Invalid("Invalid tick recovery parameters.");
        }

        var nowMs = NowMs();
        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "state", JsonSerializer.SerializeToElement(AppTickStates.Running)),
                new FilterNode(FilterOperator.Lte, "lease_until", JsonSerializer.SerializeToElement(nowMs)),
            ]);
        var request = new QueryRequest(
            Where: where,
            Sort: [new SortSpec("lease_until", SortDirection.Asc)],
            Limit: Math.Max(32, maxTicks),
            IncludeTotal: false);

        var scanned = await engine.QueryAsync(database.DatabaseKey, Collection, request, cancellationToken).ConfigureAwait(false);
        if (scanned is not QueryResponse page)
        {
            return scanned switch
            {
                EngineValidationFailure => HostFailure.Invalid("Tick scan failed."),
                CollectionNotFound or StorageFailure => HostFailure.Unavailable("Tick storage is unavailable."),
                QueryResponse => HostFailure.Internal(),
            };
        }

        var recovered = new List<AppTickRecord>(Math.Min(maxTicks, page.Items.Count));
        for (var i = 0; i < page.Items.Count && recovered.Count < maxTicks; i++)
        {
            if (!TryRead(page.Items[i], out var tick))
            {
                continue;
            }

            var claim = await RecoverExistingAsync(tick, nowMs, leaseDuration, owner, maxAttempts, cancellationToken)
                .ConfigureAwait(false);
            switch (claim)
            {
                case AppTickClaimed won:
                    recovered.Add(won.Tick);
                    break;
                case AppTickAlreadyClaimed or AppTickExhausted:
                    break;
                case HostFailure failure:
                    return recovered.Count > 0 ? new AppTickRecoveredBatch(recovered) : failure;
            }
        }

        return new AppTickRecoveredBatch(recovered);
    }

    internal async ValueTask CloseExpiredAsync(DateTimeOffset floor, CancellationToken ct)
    {
        var now = NowMs();
        var request = new QueryRequest(Where: new FilterNode(FilterOperator.And, Children:
        [
            new FilterNode(FilterOperator.Eq, "state", JsonSerializer.SerializeToElement(AppTickStates.Running)),
            new FilterNode(FilterOperator.Lt, "slot_at", JsonSerializer.SerializeToElement(floor.ToUnixTimeMilliseconds())),
            new FilterNode(FilterOperator.Lte, "lease_until", JsonSerializer.SerializeToElement(now)),
        ]), Limit: 128, IncludeTotal: false);
        if (await engine.QueryAsync(database.DatabaseKey, Collection, request, ct).ConfigureAwait(false) is not QueryResponse page) { return; }
        foreach (var row in page.Items)
        {
            if (TryRead(row, out var tick))
            {
                _ = await RecoverExistingAsync(tick, now, TimeSpan.FromSeconds(1), string.Empty, 0, ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<AppTickCleanupOutcome> CleanupAsync(
        TimeSpan olderThan,
        int batchSize = 500,
        CancellationToken cancellationToken = default)
    {
        if (olderThan < TimeSpan.Zero || batchSize < 1 || batchSize > DocumentEngine.MaxBulkDocuments)
        {
            return HostFailure.Invalid("Invalid cleanup parameters.");
        }

        var cutoffMs = NowMs() - AppQueueFormat.CeilMilliseconds(olderThan);
        var deletedTotal = 0;
        while (true)
        {
            var where = new FilterNode(
                FilterOperator.And,
                Children:
                [
                    new FilterNode(FilterOperator.Lt, "slot_at", JsonSerializer.SerializeToElement(cutoffMs)),
                    new FilterNode(FilterOperator.In, "state", TerminalStates),
                ]);
            var query = new QueryRequest(
                Where: where,
                Sort: [new SortSpec("slot_at", SortDirection.Asc)],
                Limit: batchSize,
                IncludeTotal: false);

            var scanned = await engine.QueryAsync(database.DatabaseKey, Collection, query, cancellationToken).ConfigureAwait(false);
            if (scanned is not QueryResponse page)
            {
                return scanned switch
                {
                    EngineValidationFailure => HostFailure.Invalid("Tick cleanup query failed."),
                    CollectionNotFound or StorageFailure => HostFailure.Unavailable("Tick storage is unavailable."),
                    QueryResponse => HostFailure.Internal(),
                };
            }

            if (page.Items.Count == 0)
            {
                return new AppTickCleaned(deletedTotal);
            }

            var ids = new string[page.Items.Count];
            for (var i = 0; i < page.Items.Count; i++)
            {
                ids[i] = page.Items[i].Id;
            }

            var bulkWhere = new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids));
            var deleted = await engine.DeleteManyAsync(database.DatabaseKey, Collection, new BulkDeleteRequest(bulkWhere), cancellationToken)
                .ConfigureAwait(false);
            switch (deleted)
            {
                case BulkWriteResponse response:
                    deletedTotal += response.Affected;
                    if (page.Items.Count < batchSize)
                    {
                        return new AppTickCleaned(deletedTotal);
                    }

                    break;
                case BulkWriteLimitExceeded:
                    return HostFailure.Limit("Tick cleanup batch exceeded limit.");
                case EngineValidationFailure:
                    return HostFailure.Invalid("Tick cleanup delete failed.");
                case CollectionNotFound or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure:
                    return HostFailure.Unavailable("Tick storage is unavailable.");
            }
        }
    }

    private async ValueTask<AppTickClaimOutcome> TryRecoverSlotAsync(
        string id,
        TimeSpan leaseDuration,
        string owner,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (existing is not StoredDocument doc)
        {
            return existing switch
            {
                DocumentNotFound => new AppTickAlreadyClaimed(id, AppTickStates.Succeeded, null, null),
                EngineValidationFailure => HostFailure.Invalid("Cron tick id is invalid."),
                CollectionNotFound or StorageFailure => HostFailure.Unavailable("Tick storage is unavailable."),
                StoredDocument => HostFailure.Internal(),
            };
        }

        if (!TryRead(doc, out var tick))
        {
            return HostFailure.Internal();
        }

        return await RecoverExistingAsync(tick, NowMs(), leaseDuration, owner, maxAttempts, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<AppTickClaimOutcome> RecoverExistingAsync(
        AppTickRecord tick,
        long nowMs,
        TimeSpan leaseDuration,
        string owner,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        if (tick.State != AppTickStates.Running)
        {
            return new AppTickAlreadyClaimed(tick.Id, tick.State, tick.Owner, tick.LeaseUntil);
        }

        if (tick.LeaseUntil is { } until && until.ToUnixTimeMilliseconds() > nowMs)
        {
            return new AppTickAlreadyClaimed(tick.Id, tick.State, tick.Owner, tick.LeaseUntil);
        }

        if (tick.Attempts >= maxAttempts)
        {
            var deadPatch = new JsonObject
            {
                ["state"] = AppTickStates.Failed,
                ["lease_token"] = null,
                ["lease_until"] = null,
                ["finished_at"] = nowMs,
                ["last_error"] = tick.LastError ?? "Tick lease expired after max attempts.",
            };

            var marked = await engine.UpdateDocumentConditionalAsync(
                database.DatabaseKey,
                Collection,
                tick.Id,
                JsonSerializer.SerializeToElement(deadPatch),
                partial: true,
                FormatVersion(tick.UpdatedAt),
                cancellationToken).ConfigureAwait(false);

            return marked switch
            {
                StoredDocument => new AppTickExhausted(tick.Id, tick.Attempts),
                PreconditionFailed or DocumentNotFound => new AppTickAlreadyClaimed(tick.Id, tick.State, tick.Owner, tick.LeaseUntil),
                EngineValidationFailure => HostFailure.Invalid("Tick state is invalid."),
                UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                    HostFailure.Unavailable("Tick storage is unavailable."),
            };
        }

        var leaseToken = AppQueueFormat.NewLeaseToken();
        var leaseUntilMs = nowMs + AppQueueFormat.CeilMilliseconds(leaseDuration);
        var patch = new JsonObject
        {
            ["state"] = AppTickStates.Running,
            ["attempts"] = tick.Attempts + 1,
            ["owner"] = owner,
            ["lease_token"] = leaseToken,
            ["lease_until"] = leaseUntilMs,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            tick.Id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(tick.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument saved when TryRead(saved, out var next) => new AppTickClaimed(next, Recovered: true),
            StoredDocument => HostFailure.Internal(),
            PreconditionFailed or DocumentNotFound => new AppTickAlreadyClaimed(tick.Id, tick.State, tick.Owner, tick.LeaseUntil),
            EngineValidationFailure => HostFailure.Invalid("Tick recovery is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Tick storage is unavailable."),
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
                DocumentNotFound => new AppTickLeaseLost(id),
                EngineValidationFailure => HostFailure.Invalid("Tick id is invalid."),
                CollectionNotFound or StorageFailure => HostFailure.Unavailable("Tick storage is unavailable."),
                StoredDocument => HostFailure.Internal(),
            };
        }

        var now = NowMs();
        if (!TryRead(doc, out var tick)
            || tick.State != AppTickStates.Running
            || !string.Equals(tick.LeaseToken, leaseToken, StringComparison.Ordinal)
            || tick.LeaseUntil is not { } until
            || until.ToUnixTimeMilliseconds() <= now)
        {
            return new AppTickLeaseLost(id);
        }

        return new ActiveTickLease(tick, now);
    }

    private static bool TryRead(StoredDocument doc, out AppTickRecord tick)
    {
        var data = doc.Data;
        if (!TryString(data, "project_id", out var projectId)
            || !TryString(data, "app_id", out var appId)
            || !TryString(data, "cron", out var cron)
            || !TryLong(data, "slot_at", out var slotAt)
            || !TryString(data, "state", out var state)
            || !TryInt(data, "attempts", out var attempts))
        {
            tick = default!;
            return false;
        }

        tick = new AppTickRecord(
            doc.Id,
            projectId,
            appId,
            cron,
            DateTimeOffset.FromUnixTimeMilliseconds(slotAt),
            state,
            attempts,
            OptionalString(data, "owner"),
            OptionalString(data, "lease_token"),
            TryLong(data, "lease_until", out var leaseUntil) ? DateTimeOffset.FromUnixTimeMilliseconds(leaseUntil) : null,
            TryLong(data, "finished_at", out var finishedAt) ? DateTimeOffset.FromUnixTimeMilliseconds(finishedAt) : null,
            OptionalString(data, "last_error"),
            doc.CreatedAt,
            doc.UpdatedAt,
            OptionalString(data, "tenant_id"));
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
