using System.Text;

namespace TerraScale.Apps;

public static partial class Queues
{
    public const int MaxLeaseMessages = 25;
    public const int MaxScanLimit = 50;

    private const int MaxWriteBytes = 60 * 1024;

    public static QueueLeaseResult Lease(Request request, string queue, int maxMessages = 1, QueueConsumerOptions? options = null)
    {
        options ??= new QueueConsumerOptions();
        if (Consumer(request) is { } rejected)
        {
            return rejected;
        }
        if (!IsValidCollection(options.Collection))
        {
            return new QueueRejected("collection", "Use a collection name of 1 to 63 lowercase letters, digits or '_', starting with a letter.");
        }
        if (!IsValidQueueName(queue))
        {
            return new QueueRejected("queue", $"Use a queue name of 1 to {MaxNameLength} letters, digits, '_', '-', '.' or ':'.");
        }
        if (!IsValidTenant(options.Tenant))
        {
            return new QueueRejected("tenant", $"Use a tenant of at most {MaxNameLength} letters, digits, '_', '-', '.' or ':'.");
        }
        if (maxMessages is < 1 or > MaxLeaseMessages)
        {
            return new QueueRejected("maxMessages", $"Lease 1 to {MaxLeaseMessages} messages at a time.");
        }
        if (options.ScanLimit is < 1 or > MaxScanLimit)
        {
            return new QueueRejected("scanLimit", $"Scan 1 to {MaxScanLimit} messages at a time.");
        }
        var now = request.UnixTimeMs;
        if (Expiry(now, options.VisibilityTimeout) is not { } expiresAt)
        {
            return new QueueRejected("visibilityTimeout", "Use a visibility timeout of at least one second.");
        }
        var collection = options.Collection;
        var tenant = options.Tenant;
        if (request.Results is null)
        {
            var limit = Math.Max(options.ScanLimit, maxMessages);
            return new QueueRead(() => Response.Query(DocumentQuery.From(collection)
                .Equal(QueueFields.Tenant, tenant)
                .Equal(QueueFields.Queue, queue)
                .In(QueueFields.State, QueueFields.Ready, QueueFields.Leased)
                .LessOrEqual(QueueFields.VisibleAt, now)
                .OrderBy(QueueFields.VisibleAt)
                .Take(limit)));
        }
        if (ResultsFor(request, collection) is not { } rows)
        {
            return new QueueRejected("results", "Read the queue with this lease before claiming messages.");
        }
        var owner = string.IsNullOrEmpty(options.ConsumerId)
            ? request.InvocationId.Length > 0 ? request.InvocationId : "app"
            : options.ConsumerId;
        var leases = new List<QueueLease>();
        var exhausted = new List<QueueExhausted>();
        var writes = new List<QueueWrite>();
        var bytes = 0;
        foreach (var row in rows)
        {
            if (leases.Count >= maxMessages || writes.Count >= MaxLeaseMessages)
            {
                break;
            }
            if (!QueueRecord.TryRead(row, out var record) || record.Tenant != tenant || record.Queue != queue
                || record.State is not (QueueFields.Ready or QueueFields.Leased) || record.VisibleAtMs > now)
            {
                continue;
            }
            QueueWrite write;
            if (record.Attempts >= record.MaxAttempts)
            {
                write = DeadLetterWrite(collection, record, QueueFields.ReasonMaxAttempts, record.LastError, now);
                if (!Fits(ref bytes, write))
                {
                    if (writes.Count > 0)
                    {
                        continue;
                    }
                    write = CompactDeadLetterWrite(collection, record, QueueFields.ReasonMaxAttempts, record.LastError, now);
                    if (!Fits(ref bytes, write))
                    {
                        continue;
                    }
                }
                exhausted.Add(new QueueExhausted(record.Id, record.Attempts));
                writes.Add(write);
                continue;
            }
            var leaseId = QueueRecord.NewLeaseId();
            var attempt = record.Attempts + 1;
            write = record.Patch(collection,
                (QueueFields.State, QueueFields.Leased),
                (QueueFields.Attempts, attempt),
                (QueueFields.VisibleAt, expiresAt),
                (QueueFields.LeaseOwner, owner),
                (QueueFields.LeaseId, leaseId));
            if (!Fits(ref bytes, write))
            {
                break;
            }
            leases.Add(new QueueLease(collection, record, attempt, expiresAt, leaseId));
            writes.Add(write);
        }
        return writes.Count == 0 ? new QueueEmpty(queue) : new QueueLeased(leases, exhausted, writes);
    }

    internal static QueueRejected? Consumer(Request request)
    {
        if (request.Method != "POST")
        {
            return new QueueRejected("method", "Change queue messages from a POST request.");
        }
        if (!request.HasDatabase)
        {
            return new QueueRejected("database", "Connect a database to the app before changing queue messages.");
        }
        if (request.UnixTimeMs is <= 0 or > MaxTimestampMs)
        {
            return new QueueRejected("time", "The request has no valid timestamp.");
        }
        return null;
    }

    internal static long CeilMilliseconds(TimeSpan delay) =>
        delay.Ticks / TimeSpan.TicksPerMillisecond + (delay.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);

    internal static long? After(long now, TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            return null;
        }
        var wait = CeilMilliseconds(delay);
        return wait > MaxTimestampMs - now ? null : now + wait;
    }

    internal static IReadOnlyList<Document>? ResultsFor(Request request, string collection)
    {
        foreach (var set in request.Results ?? [])
        {
            if (set.Collection == collection)
            {
                return set.Rows;
            }
        }
        return null;
    }

    internal static QueueWrite DeadLetterWrite(string collection, QueueRecord record, string reason, string? error, long now) =>
        error is null
            ? record.Rewrite(collection, LeaseFields,
                (QueueFields.State, QueueFields.Dead),
                (QueueFields.DeadReason, reason),
                (QueueFields.FinishedAt, now))
            : record.Rewrite(collection, LeaseFields,
                (QueueFields.State, QueueFields.Dead),
                (QueueFields.DeadReason, reason),
                (QueueFields.FinishedAt, now),
                (QueueFields.LastError, QueueFields.Truncate(error)));

    private static readonly string[] LeaseFields = [QueueFields.LeaseOwner, QueueFields.LeaseId];

    private static readonly string[] LeaseAndErrorFields = [QueueFields.LeaseOwner, QueueFields.LeaseId, QueueFields.LastError];

    private static readonly string[] LeaseAndPayloadFields = [QueueFields.LeaseOwner, QueueFields.LeaseId, QueueFields.Payload, QueueFields.LastError];

    private static QueueWrite CompactDeadLetterWrite(string collection, QueueRecord record, string reason, string? error, long now)
    {
        if (error is not null)
        {
            var withoutError = record.Rewrite(collection, LeaseAndErrorFields,
                (QueueFields.State, QueueFields.Dead),
                (QueueFields.DeadReason, reason),
                (QueueFields.FinishedAt, now));
            if (WriteBytes(withoutError) <= MaxWriteBytes)
            {
                return withoutError;
            }
        }
        return record.Rewrite(collection, LeaseAndPayloadFields,
            (QueueFields.State, QueueFields.Dead),
            (QueueFields.DeadReason, reason),
            (QueueFields.FinishedAt, now));
    }

    private static long? Expiry(long now, TimeSpan timeout) =>
        timeout < TimeSpan.FromSeconds(1) ? null : After(now, timeout);

    private static int WriteBytes(QueueWrite write) =>
        write.Json is null ? 0 : Encoding.UTF8.GetByteCount(write.Json);

    private static bool Fits(ref int bytes, QueueWrite write)
    {
        var size = WriteBytes(write);
        if (bytes + size > MaxWriteBytes)
        {
            return false;
        }
        bytes += size;
        return true;
    }
}
