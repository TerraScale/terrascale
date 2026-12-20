namespace TerraScale.Apps;

public static partial class Queues
{
    private static readonly string[] CompletedFields =
        [QueueFields.Payload, QueueFields.LeaseOwner, QueueFields.LeaseId, QueueFields.LastError];

    private readonly record struct Held(QueueRecord Record, long Now);

    private readonly union Holding(QueueRead, Held, QueueLeaseLost, QueueRejected);

    public static QueueAckResult Ack(Request request, QueueLeaseRef lease, QueueConsumerOptions? options = null) =>
        Hold(request, lease) switch
        {
            QueueRead read => read,
            QueueLeaseLost lost => lost,
            QueueRejected rejected => rejected,
            Held held when (options ?? new QueueConsumerOptions()).KeepCompletedKeys && held.Record.Key is not null =>
                new QueueAcked(lease.Id, true, held.Record.Rewrite(lease.Collection, CompletedFields,
                    (QueueFields.State, QueueFields.Done),
                    (QueueFields.FinishedAt, held.Now))),
            Held held => new QueueAcked(lease.Id, false, held.Record.Delete(lease.Collection)),
        };

    public static QueueRetryResult Retry(
        Request request, QueueLeaseRef lease, string? error = null, TimeSpan? delay = null, QueueConsumerOptions? options = null)
    {
        options ??= new QueueConsumerOptions();
        if (delay < TimeSpan.Zero || options.RetryBaseDelay < TimeSpan.Zero || options.RetryMaxDelay < options.RetryBaseDelay)
        {
            return new QueueRejected("delay", "Use retry delays of zero or more, with a maximum no shorter than the base delay.");
        }
        return Hold(request, lease) switch
        {
            QueueRead read => read,
            QueueLeaseLost lost => lost,
            QueueRejected rejected => rejected,
            Held held when held.Record.Attempts >= held.Record.MaxAttempts => new QueueDeadLettered(lease.Id,
                QueueFields.ReasonMaxAttempts, held.Record.Attempts,
                DeadLetterWrite(lease.Collection, held.Record, QueueFields.ReasonMaxAttempts, error, held.Now)),
            Held held => After(held.Now, delay ?? Backoff(held.Record.Attempts, options)) switch
            {
                long visibleAt => new QueueRetryScheduled(lease.Id, held.Record.Attempts, visibleAt,
                    RetryWrite(lease.Collection, held.Record, error, visibleAt)),
                null => new QueueRejected("delay", "Use a shorter delay."),
            },
        };
    }

    public static QueueDeadLetterResult DeadLetter(Request request, QueueLeaseRef lease, string? error = null) =>
        Hold(request, lease) switch
        {
            QueueRead read => read,
            QueueLeaseLost lost => lost,
            QueueRejected rejected => rejected,
            Held held => new QueueDeadLettered(lease.Id, QueueFields.ReasonRejected, held.Record.Attempts,
                DeadLetterWrite(lease.Collection, held.Record, QueueFields.ReasonRejected, error, held.Now)),
        };

    public static QueueExtendResult ExtendLease(
        Request request, QueueLeaseRef lease, TimeSpan? visibilityTimeout = null, QueueConsumerOptions? options = null)
    {
        var timeout = visibilityTimeout ?? (options ?? new QueueConsumerOptions()).VisibilityTimeout;
        if (timeout < TimeSpan.FromSeconds(1))
        {
            return new QueueRejected("visibilityTimeout", "Use a visibility timeout of at least one second.");
        }
        return Hold(request, lease) switch
        {
            QueueRead read => read,
            QueueLeaseLost lost => lost,
            QueueRejected rejected => rejected,
            Held held => After(held.Now, timeout) switch
            {
                long expiresAt => new QueueLeaseExtended(lease, expiresAt,
                    held.Record.Patch(lease.Collection, (QueueFields.VisibleAt, expiresAt))),
                null => new QueueRejected("visibilityTimeout", "Use a shorter visibility timeout."),
            },
        };
    }

    private static Holding Hold(Request request, QueueLeaseRef lease)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lease);
        if (Consumer(request) is { } rejected)
        {
            return rejected;
        }
        if (!IsValidCollection(lease.Collection) || !IsValidQueueName(lease.Queue) || !IsValidTenant(lease.Tenant)
            || !IsValidDocumentId(lease.Id) || lease.LeaseId is not { Length: > 0 and <= MaxNameLength })
        {
            return new QueueRejected("lease", "Use a lease returned by Queues.Lease.");
        }
        if (request.Results is null)
        {
            var collection = lease.Collection;
            var id = lease.Id;
            return new QueueRead(() => Response.Find(collection, id));
        }
        if (ResultsFor(request, lease.Collection) is not { } rows)
        {
            return new QueueRejected("results", "Read the leased message before changing it.");
        }
        foreach (var row in rows)
        {
            if (row.Id == lease.Id)
            {
                return QueueRecord.TryRead(row, out var record) && record.Tenant == lease.Tenant && record.Queue == lease.Queue
                    && record.State == QueueFields.Leased && record.LeaseId == lease.LeaseId && record.VisibleAtMs > request.UnixTimeMs
                    ? new Held(record, request.UnixTimeMs)
                    : new QueueLeaseLost(lease.Id);
            }
        }
        return new QueueLeaseLost(lease.Id);
    }

    private static QueueWrite RetryWrite(string collection, QueueRecord record, string? error, long visibleAt) =>
        error is null
            ? record.Rewrite(collection, LeaseFields,
                (QueueFields.State, QueueFields.Ready),
                (QueueFields.VisibleAt, visibleAt))
            : record.Rewrite(collection, LeaseFields,
                (QueueFields.State, QueueFields.Ready),
                (QueueFields.VisibleAt, visibleAt),
                (QueueFields.LastError, QueueFields.Truncate(error)));

    private static TimeSpan Backoff(int attempt, QueueConsumerOptions options)
    {
        var baseTicks = options.RetryBaseDelay.Ticks;
        var maxTicks = options.RetryMaxDelay.Ticks;
        if (baseTicks <= 0)
        {
            return TimeSpan.Zero;
        }
        var exponent = Math.Clamp(attempt - 1, 0, 30);
        return baseTicks > maxTicks >> exponent ? options.RetryMaxDelay : TimeSpan.FromTicks(baseTicks << exponent);
    }

    private static bool IsValidDocumentId(string? id) =>
        id is { Length: >= 1 and <= 128 } && id.AsSpan().IndexOfAnyExcept(DocumentIdChars) < 0;

    private static readonly System.Buffers.SearchValues<char> DocumentIdChars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
}
