using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public sealed partial class QueueHandle<T>
{
    private static readonly IReadOnlyList<string> CompletedUnset =
        [QueueRecordFormat.Payload, QueueRecordFormat.LeaseOwner, QueueRecordFormat.LeaseId, QueueRecordFormat.LastError];

    private static readonly IReadOnlyList<string> RequeueUnset =
        [QueueRecordFormat.DeadReason, QueueRecordFormat.FinishedAt, QueueRecordFormat.LeaseOwner, QueueRecordFormat.LeaseId];

    public async Task<AckOutcome> AckAsync(QueueLease<T> lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CheckScope(lease.Tenant, lease.Queue, lease.Version, nameof(lease));
        if (Options.KeepCompletedKeys && lease.Key is not null)
        {
            var patch = new JsonObject
            {
                [QueueRecordFormat.State] = QueueRecordFormat.Done,
                [QueueRecordFormat.FinishedAt] = NowMs(),
            };
            var retained = await Store.UpdateAsync(
                lease.Id,
                patch,
                new UpdateOptions { ExpectedUpdatedAt = lease.Version, Unset = CompletedUnset },
                cancellationToken).ConfigureAwait(false);
            return retained switch
            {
                StoredDocument => new QueueAcked(lease.Id, true),
                ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
                ApiFailure failure => failure,
            };
        }
        var deleted = await Store.DeleteAsync(lease.Id, lease.Version, cancellationToken).ConfigureAwait(false);
        return deleted switch
        {
            DeletedResponse => new QueueAcked(lease.Id, false),
            ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
            ApiFailure failure => failure,
        };
    }

    public async Task<RetryOutcome> RetryAsync(
        QueueLease<T> lease,
        string? error = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CheckScope(lease.Tenant, lease.Queue, lease.Version, nameof(lease));
        if (lease.Attempt >= lease.MaxAttempts)
        {
            var exhausted = await DeadLetterRecordAsync(lease.Id, lease.Version, QueueRecordFormat.ReasonMaxAttempts, error, cancellationToken)
                .ConfigureAwait(false);
            return exhausted switch
            {
                StoredDocument => new QueueDeadLettered(lease.Id, QueueRecordFormat.ReasonMaxAttempts, lease.Attempt),
                ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
                ApiFailure failure => failure,
            };
        }
        var wait = delay ?? Backoff(lease.Attempt);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(delay));
        var visibleAt = NowMs() + CeilMilliseconds(wait);
        var patch = new JsonObject
        {
            [QueueRecordFormat.State] = QueueRecordFormat.Ready,
            [QueueRecordFormat.VisibleAt] = visibleAt,
        };
        if (error is not null)
        {
            patch[QueueRecordFormat.LastError] = QueueRecordFormat.Truncate(error);
        }
        var updated = await Store.UpdateAsync(
            lease.Id,
            patch,
            new UpdateOptions { ExpectedUpdatedAt = lease.Version, Unset = LeaseFields },
            cancellationToken).ConfigureAwait(false);
        return updated switch
        {
            StoredDocument => new QueueRetryScheduled(lease.Id, lease.Attempt, FromMs(visibleAt)),
            ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
            ApiFailure failure => failure,
        };
    }

    public async Task<DeadLetterOutcome> DeadLetterAsync(QueueLease<T> lease, string? error = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CheckScope(lease.Tenant, lease.Queue, lease.Version, nameof(lease));
        var updated = await DeadLetterRecordAsync(lease.Id, lease.Version, QueueRecordFormat.ReasonRejected, error, cancellationToken)
            .ConfigureAwait(false);
        return updated switch
        {
            StoredDocument => new QueueDeadLettered(lease.Id, QueueRecordFormat.ReasonRejected, lease.Attempt),
            ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
            ApiFailure failure => failure,
        };
    }

    public async Task<ListDeadLettersOutcome> ListDeadLettersAsync(
        int limit = 50,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        var request = new QueryRequest(
            Filter.And(ScopeFilter(), Filter.Eq(QueueRecordFormat.State, QueueRecordFormat.Dead)),
            Limit: limit)
        {
            Cursor = cursor,
            IncludeTotal = false,
        };
        var page = await Store.QueryAsync(request, cancellationToken).ConfigureAwait(false);
        return page switch
        {
            QueryResponse response => new QueueDeadLetterPage(DeadLetters(response.Items), response.NextCursor),
            ApiFailure failure => failure,
        };
    }

    public async Task<RequeueOutcome> RequeueAsync(
        QueueDeadLetter letter,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(letter);
        CheckScope(letter.Tenant, letter.Queue, letter.Version, nameof(letter));
        var wait = delay ?? TimeSpan.Zero;
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(delay));
        var visibleAt = NowMs() + CeilMilliseconds(wait);
        var patch = new JsonObject
        {
            [QueueRecordFormat.State] = QueueRecordFormat.Ready,
            [QueueRecordFormat.Attempts] = 0,
            [QueueRecordFormat.VisibleAt] = visibleAt,
        };
        var updated = await Store.UpdateAsync(
            letter.Id,
            patch,
            new UpdateOptions { ExpectedUpdatedAt = letter.Version, Unset = RequeueUnset },
            cancellationToken).ConfigureAwait(false);
        return updated switch
        {
            StoredDocument => new QueueRequeued(letter.Id, FromMs(visibleAt)),
            ApiFailure failure when IsStale(failure) => new QueueRecordChanged(letter.Id),
            ApiFailure failure => failure,
        };
    }

    public async Task<DeleteDeadLetterOutcome> DeleteDeadLetterAsync(QueueDeadLetter letter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(letter);
        CheckScope(letter.Tenant, letter.Queue, letter.Version, nameof(letter));
        var deleted = await Store.DeleteAsync(letter.Id, letter.Version, cancellationToken).ConfigureAwait(false);
        return deleted switch
        {
            DeletedResponse => new QueueRecordDeleted(letter.Id),
            ApiFailure failure when IsStale(failure) => new QueueRecordChanged(letter.Id),
            ApiFailure failure => failure,
        };
    }

    public Task<BulkWriteOutcome> PurgeCompletedAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(olderThan, TimeSpan.Zero);
        var cutoff = NowMs() - CeilMilliseconds(olderThan);
        return Store.BulkDeleteAsync(
            Filter.And(
                ScopeFilter(),
                Filter.Eq(QueueRecordFormat.State, QueueRecordFormat.Done),
                Filter.Lt(QueueRecordFormat.FinishedAt, cutoff)),
            cancellationToken);
    }

    private TimeSpan Backoff(int attempt)
    {
        var baseTicks = Options.RetryBaseDelay.Ticks;
        var maxTicks = Options.RetryMaxDelay.Ticks;
        if (baseTicks == 0)
        {
            return TimeSpan.Zero;
        }
        var exponent = Math.Clamp(attempt - 1, 0, 30);
        return baseTicks > maxTicks >> exponent ? Options.RetryMaxDelay : TimeSpan.FromTicks(baseTicks << exponent);
    }

    private List<QueueDeadLetter> DeadLetters(IReadOnlyList<StoredDocument> items)
    {
        var letters = new List<QueueDeadLetter>(items.Count);
        foreach (var item in items)
        {
            if (QueueRecord.TryRead(item, out var record) && InScope(record) && record.State == QueueRecordFormat.Dead)
            {
                letters.Add(new QueueDeadLetter(
                    record.Id,
                    record.Key,
                    record.DeadReason ?? QueueRecordFormat.ReasonRejected,
                    record.Attempts,
                    record.MaxAttempts,
                    record.LastError,
                    FromMs(record.EnqueuedAtMs),
                    record.FinishedAtMs is { } finished ? FromMs(finished) : null,
                    record.Payload,
                    record.Version) { Tenant = record.Tenant, Queue = record.Queue });
            }
        }
        return letters;
    }
}
