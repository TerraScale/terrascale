using System.Net;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    public const int MaxRevocationPage = 1000;
    public const int MaxRevocationWaitSeconds = 25;
    public const int EventRetentionDays = 90;

    private const int CleanupBatch = 200;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RevocationRetention = TimeSpan.FromDays(1);

    public async ValueTask<PoolResult<PoolRevocationList>> RevocationsAsync(PoolContext pool, long? after, int waitSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (after is < 0 || waitSeconds is < 0 or > MaxRevocationWaitSeconds)
        {
            return Invalid($"after is a cursor from a previous answer and waitSeconds is from 0 to {MaxRevocationWaitSeconds}.");
        }

        var signal = _revocationSignals.GetOrAdd(pool.Key, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var read = await ReadRevocationsAsync(pool, after, cancellationToken);
        if (waitSeconds == 0 || after is null || read is not PoolRevocationList { Items.Count: 0, Reset: false })
        {
            return read;
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromSeconds(waitSeconds), time, wait.Token));
        await wait.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return signal.Task.IsCompleted ? await ReadRevocationsAsync(pool, after, cancellationToken) : read;
    }

    public async ValueTask<PoolResult<PoolEventList>> EventsAsync(PoolContext pool, string? userId, int limit, string? cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (limit is < 1 or > MaxPage)
        {
            return Invalid($"limit must be from 1 to {MaxPage}.");
        }

        var query = new QueryRequest(
            userId is null ? null : PoolStorage.Eq("user_id", userId),
            [new SortSpec("at", SortDirection.Desc), new SortSpec("id", SortDirection.Desc)],
            Limit: limit, Cursor: cursor, IncludeTotal: false);
        return await _storage.QueryAsync(pool.Key, PoolSchema.Events, query, cancellationToken) switch
        {
            QueryResponse page => new PoolEventList([.. page.Items.Select(static item => new PoolEvent(
                item.Id, item.Text("type") ?? string.Empty, item.Text("user_id"), item.Text("session_id"), item.Text("ip"), item.Text("detail"),
                item.Time("at") ?? item.CreatedAt))], page.NextCursor),
            PoolError error => error,
        };
    }

    private async ValueTask<PoolResult<PoolRevocationList>> ReadRevocationsAsync(PoolContext pool, long? after, CancellationToken cancellationToken)
    {
        var counter = await _storage.GetAsync(pool.Key, PoolSchema.Pool, PoolSchema.CounterId, cancellationToken);
        if (counter is not StoredDocument current)
        {
            return Fail(counter, new PoolError(503, "user_pool_not_ready", "This user pool is still being prepared. Try again.", TimeSpan.FromSeconds(1)));
        }

        var last = current.Number("sequence") ?? 0;
        var reset = after > last;
        var where = after is { } cursor && !reset
            ? PoolStorage.Compare(FilterOperator.Gt, "sequence", cursor)
            : PoolStorage.Compare(FilterOperator.Gte, "at", Now() - PoolRules.MaxAccessTokenSeconds * 1000L);
        return await _storage.QueryAsync(
            pool.Key, PoolSchema.Revocations, new QueryRequest(where, [new SortSpec("sequence")], Limit: MaxRevocationPage, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse page => new PoolRevocationList(
                [.. page.Items.Select(static item => new PoolRevocation(
                    item.Number("sequence") ?? 0, item.Text("session_id") ?? string.Empty, item.Text("user_id") ?? string.Empty,
                    item.Text("reason") ?? string.Empty, item.Time("at") ?? item.CreatedAt))],
                page.Items is [.., var newest] ? newest.Number("sequence") ?? last : last,
                reset),
            PoolError error => error,
        };
    }

    private void Record(PoolWrites writes, string type, string? userId = null, string? sessionId = null, PoolClient? client = null, string? detail = null) =>
        writes.Create(PoolSchema.Events, null, new()
        {
            ["type"] = type,
            ["user_id"] = userId,
            ["session_id"] = sessionId,
            ["ip"] = client?.Ip,
            ["detail"] = detail is { Length: > 200 } ? detail[..200] : detail,
            ["at"] = Now(),
        });

    private async ValueTask<PoolError?> ForgetAddressesAsync(PoolContext pool, string userId, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var found = await _storage.QueryAsync(
                pool.Key, PoolSchema.Events, new QueryRequest(PoolStorage.Eq("user_id", userId), [new SortSpec("at"), new SortSpec("id")], Limit: CleanupBatch, Cursor: cursor, IncludeTotal: false), cancellationToken);
            if (found is not QueryResponse page)
            {
                return Fail(found);
            }

            var writes = new PoolWrites();
            foreach (var item in page.Items.Where(static item => item.Text("ip") is not null))
            {
                writes.Update(PoolSchema.Events, item, new() { ["ip"] = null });
            }

            if (writes.Operations.Count > 0 && await _storage.CommitAsync(pool.Key, writes) is PoolError error)
            {
                return error;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return null;
    }

    private static PoolClient? Clean(PoolClient? client)
    {
        if (client is null)
        {
            return null;
        }

        var agent = client.UserAgent is { Length: > 0 } text ? new string([.. text.Where(static c => !char.IsControl(c)).Take(256)]) : null;
        return new PoolClient(IPAddress.TryParse(client.Ip, out var address) ? address.ToString() : null, agent);
    }

    private void CleanSoon(PoolContext pool)
    {
        var now = time.GetTimestamp();
        var due = _cleaned.TryGetValue(pool.Key, out var last)
            ? time.GetElapsedTime(last) >= CleanupInterval && _cleaned.TryUpdate(pool.Key, now, last)
            : _cleaned.TryAdd(pool.Key, now);
        if (due)
        {
            _ = Task.Run(() => CleanAsync(pool));
        }
    }

    private async Task CleanAsync(PoolContext pool)
    {
        try
        {
            var now = Now();
            await RemoveAsync(pool, PoolSchema.Tokens, "expires_at", now);
            await RemoveAsync(pool, PoolSchema.Sessions, "idle_until", now);
            await RemoveAsync(pool, PoolSchema.Failures, "since", now - (long)FailureWindow.TotalMilliseconds, PoolStorage.Compare(FilterOperator.Lt, "locked_until", now));
            await RemoveAsync(pool, PoolSchema.Revocations, "at", now - (long)RevocationRetention.TotalMilliseconds);
            await RemoveAsync(pool, PoolSchema.Events, "at", now - EventRetentionDays * 86_400_000L);
            await RemoveAsync(pool, PoolSchema.Events, "at", now - 3_600_000L, PoolStorage.Eq("type", UnknownUserEvent));
            await RetireLegacyWorkAsync(pool);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogCleanupFailed(logger, pool.ProjectId, pool.Name, exception);
        }
    }

    private static readonly string[] IdOnlySelect = ["id"];

    private async ValueTask RemoveAsync(PoolContext pool, string collection, string field, long before, FilterNode? also = null)
    {
        var old = PoolStorage.Compare(FilterOperator.Lt, field, before);
        var where = also is null ? old : new FilterNode(FilterOperator.And, Children: [old, also]);
        while (await _storage.QueryAsync(
            pool.Key, collection, new QueryRequest(where, Select: IdOnlySelect, Limit: CleanupBatch, IncludeTotal: false), CancellationToken.None)
            is QueryResponse { Items: { Count: > 0 } items })
        {
            var ids = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                ids[i] = items[i].Id;
            }

            var deleted = await engine.DeleteManyAsync(
                pool.Key,
                collection,
                new BulkDeleteRequest(PoolStorage.Compare(FilterOperator.In, "id", ids)),
                CancellationToken.None);
            var affected = deleted switch
            {
                BulkWriteResponse response => response.Affected,
                BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => -1,
            };
            if (affected <= 0 || items.Count < CleanupBatch)
            {
                return;
            }
        }
    }

    private async ValueTask RetireLegacyWorkAsync(PoolContext pool)
    {
        using var gate = await _gates.AcquireAsync("legacy:" + pool.Key, CancellationToken.None);
        if (await _storage.GetAsync(pool.Key, PoolSchema.Pool, PoolSchema.SettingsId, CancellationToken.None) is StoredDocument settings
            && (settings.Number("legacy_sha1") > 0 || settings.Number("legacy_sha256") > 0 || settings.Number("legacy_sha512") > 0)
            && await _storage.QueryAsync(
                pool.Key, PoolSchema.Users, new QueryRequest(PoolStorage.Eq("password_legacy", true), Limit: 1, IncludeTotal: false), CancellationToken.None)
                is QueryResponse { Items.Count: 0 })
        {
            await _storage.CommitAsync(pool.Key, new PoolWrites().Update(PoolSchema.Pool, settings, new() { ["legacy_sha1"] = 0, ["legacy_sha256"] = 0, ["legacy_sha512"] = 0 }));
        }
    }

    [LoggerMessage(EventId = 7610, Level = LogLevel.Warning, Message = "Cleaning expired records of user pool {Pool} in project {ProjectId} failed; it runs again later")]
    private static partial void LogCleanupFailed(ILogger logger, string projectId, string pool, Exception exception);
}
