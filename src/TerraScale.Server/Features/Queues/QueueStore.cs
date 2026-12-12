using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueStore(DocumentEngine engine, TimeProvider timeProvider, BillingStore billing)
    : IServerInitializer, IDisposable
{
    public const string Collection = "queue_jobs";
    public const int MaxPayloadBytes = 16 * 1024;
    private const int MaxSealedMailBytes = 20 * 1024;
    public const int MaxJobsPerProject = 1000;
    public const int MaxDelaySeconds = 30 * 24 * 60 * 60;
    public const int MaxLeaseSeconds = 900;
    private const string Pending = "pending";
    private const string Leased = "leased";
    private const string Completed = "completed";
    private const string Failed = "failed";
    private const string Cancelled = "cancelled";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);
    private readonly KeyedGatePool _mutations = new();

    public void Dispose() => _mutations.Dispose();

    public static bool ValidQueue(string? name) =>
        name is { Length: >= 1 and <= 32 } && char.IsAsciiLetterLower(name[0])
        && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');

    internal static string IdFor(string projectId, string queue, string key) => projectId + "_" + Digest(queue + "/" + key);

    public static bool ValidKey(string? key) => key is { Length: >= 1 and <= 128 }
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    internal static bool ValidPayload(JsonElement payload, bool sealedMail = false)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return false;
        }
        var bytes = JsonMarshal.GetRawUtf8Value(payload);
        if (bytes.Length > (sealedMail ? MaxSealedMailBytes : MaxPayloadBytes))
        {
            return false;
        }
        var reader = new Utf8JsonReader(bytes);
        while (reader.Read())
        {
            if (reader.CurrentDepth > 32)
            {
                return false;
            }
        }
        return true;
    }

    public ValueTask<QueueOutcome> EnqueueAsync(
        string projectId, string ownerId, string queue, EnqueueJobRequest request, CancellationToken ct) =>
        EnqueueAsync(projectId, ownerId, queue, request, null, ct);

    internal async ValueTask<QueueOutcome> EnqueueAsync(
        string projectId, string ownerId, string queue, EnqueueJobRequest request, string? contentDigest, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidQueue(queue) || !ValidKey(request.Key) || request.DelaySeconds is < 0 or > MaxDelaySeconds)
        {
            return Invalid("Choose a queue, an idempotency key of 1–128 characters and a delay of 0–2592000 seconds.");
        }

        if (!ValidPayload(request.Payload, contentDigest is not null && queue == ProjectMail.Queue))
        {
            return Invalid("Provide a non-null JSON payload of at most 16384 bytes and 32 levels.");
        }

        var id = IdFor(projectId, queue, request.Key);
        if (contentDigest is not null && !ValidHash(contentDigest))
        {
            return Invalid("Invalid content digest.");
        }
        var digest = contentDigest ?? Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { request.DelaySeconds, request.Payload }, ServerJson.Options)));
        await using var gate = await _mutations.AcquireAsync(projectId, ct);
        var now = timeProvider.GetUtcNow();
        return await ReadAsync(projectId, queue, id, ct) switch
        {
            Entry e when e.Job.CompletedAt <= now - Retention =>
                await EnqueueFreshAsync(projectId, ownerId, queue, id, request, digest, now, e, ct),
            Entry e when e.Digest == digest => Visible(e, now),
            Entry => new QueueFailure(409, "job_key_reused", "The key already identifies a different job payload or delay."),
            MissingJob => await EnqueueFreshAsync(projectId, ownerId, queue, id, request, digest, now, null, ct),
            QueueFailure error => error,
        };
    }

    public async ValueTask<QueueOutcome> GetAsync(string projectId, string queue, string id, CancellationToken ct)
    {
        return await ReadAsync(projectId, queue, id, ct) switch
        {
            Entry entry => Visible(entry, timeProvider.GetUtcNow()),
            MissingJob => Missing(),
            QueueFailure error => error,
        };
    }

    public async ValueTask<QueueOutcome> LeaseAsync(
        string projectId, string queue, LeaseJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidQueue(queue) || request.Seconds is < 1 or > MaxLeaseSeconds)
        {
            return Invalid("Choose a queue and a lease of 1–900 seconds.");
        }

        await using var gate = await _mutations.AcquireAsync(projectId, ct);
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children:
            [
                Project(projectId),
                new FilterNode(FilterOperator.Eq, "queue", Value(queue)),
                new FilterNode(FilterOperator.Eq, "terminal_ms", Value(0L)),
                new FilterNode(FilterOperator.Lte, "due_ms", Value(timeProvider.GetUtcNow().ToUnixTimeMilliseconds())),
            ]),
            Sort: [new SortSpec("due_ms"), new SortSpec("id")],
            Limit: 1,
            IncludeTotal: false);

        return await engine.QueryAsync(SystemStore.SystemDb, Collection, query, ct) switch
        {
            QueryResponse { Items: [var document] } => Parse(document, projectId, queue) switch
            {
                Entry entry => await ClaimAsync(entry, request.Seconds, ct),
                MissingJob => Storage(),
                QueueFailure failure => failure,
            },
            QueryResponse { Items.Count: 0 } => new JobLease(null, null, null, null),
            QueryResponse or CollectionNotFound or EngineValidationFailure or StorageFailure => Storage(),
        };
    }

    public ValueTask<QueueOutcome> CompleteAsync(
        string projectId, string queue, string id, CompleteJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TransitionAsync(projectId, queue, id, Completed, request.Receipt, 0, ct);
    }

    public ValueTask<QueueOutcome> ReleaseAsync(
        string projectId, string queue, string id, ReleaseJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TransitionAsync(projectId, queue, id, Pending, request.Receipt, request.DelaySeconds, ct);
    }

    internal ValueTask<QueueOutcome> FailAsync(string projectId, string queue, string id, string receipt, CancellationToken ct) =>
        TransitionAsync(projectId, queue, id, Failed, receipt, 0, ct);

    public ValueTask<QueueOutcome> CancelAsync(string projectId, string queue, string id, CancellationToken ct) =>
        TransitionAsync(projectId, queue, id, Cancelled, null, 0, ct);

    private async ValueTask<QueueOutcome> ClaimAsync(Entry entry, int seconds, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        if (entry.Job.CompletedAt is not null || entry.Job.AvailableAt > now || entry.Job.Attempts == int.MaxValue)
        {
            return Conflict();
        }
        var receipt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var until = now.AddSeconds(seconds).ToUnixTimeMilliseconds();
        var patch = Value(new
        {
            status = Leased,
            due_ms = until,
            attempts = entry.Job.Attempts + 1,
            receipt_hash = Digest(receipt),
        });
        return await UpdateAsync(entry, patch, ct) switch
        {
            Entry claimed => new JobLease(claimed.Job, receipt, claimed.Payload, claimed.Job.AvailableAt),
            MissingJob => Missing(),
            QueueFailure error => error,
        };
    }

    private async ValueTask<QueueOutcome> TransitionAsync(
        string projectId, string queue, string id, string next, string? receipt, int delay, CancellationToken ct)
    {
        if (delay is < 0 or > MaxDelaySeconds || next != Cancelled && !ValidHash(receipt))
        {
            return Invalid("Provide a lease receipt and a delay of 0–2592000 seconds.");
        }
        await using var gate = await _mutations.AcquireAsync(projectId, ct);
        return await ReadAsync(projectId, queue, id, ct) switch
        {
            Entry entry => await TransitionAsync(entry, next, receipt, delay, ct),
            MissingJob => Missing(),
            QueueFailure error => error,
        };
    }

    private async ValueTask<QueueOutcome> TransitionAsync(Entry entry, string next, string? receipt, int delay, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var job = Visible(entry, now);
        if (next == Cancelled)
        {
            if (job.Status == Cancelled)
            {
                return job;
            }
            if (job.Status != Pending)
            {
                return Conflict();
            }
        }
        else
        {
            if (entry.ReceiptHash is null || receipt is null || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(entry.ReceiptHash), SHA256.HashData(Encoding.UTF8.GetBytes(receipt))))
            {
                return Conflict();
            }
            if (job.Status == next && next is Completed or Failed)
            {
                return job;
            }
            if (job.Status != Leased)
            {
                return Conflict();
            }
        }

        var patch = new Dictionary<string, object?>
        {
            ["status"] = next,
            ["due_ms"] = now.AddSeconds(delay).ToUnixTimeMilliseconds(),
        };
        if (next is not (Completed or Failed))
        {
            patch["receipt_hash"] = null;
        }
        if (next != Pending)
        {
            patch["terminal_ms"] = now.ToUnixTimeMilliseconds();
            patch["payload_bytes"] = 0;
            patch["payload"] = null;
        }
        return await UpdateAsync(entry, Value(patch), ct) switch
        {
            Entry updated => updated.Job,
            MissingJob => Missing(),
            QueueFailure error => error,
        };
    }

    private static QueueJob Visible(Entry entry, DateTimeOffset now) =>
        entry.Job.Status == Leased && entry.Job.AvailableAt <= now ? entry.Job with { Status = Pending } : entry.Job;

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, ServerJson.Options);
    private static FilterNode Project(string projectId) => new(FilterOperator.Eq, "project_id", Value(projectId));

    private static QueueFailure Invalid(string message) => new(400, "invalid_job", message);
    private static QueueFailure Missing() => new(404, "job_not_found", "The queue job was not found.");
    private static QueueFailure Conflict() => new(409, "job_conflict", "The job changed or its lease is no longer valid.");
    private static QueueFailure Storage() => new(503, "queue_unavailable", "Queue storage is unavailable.");
}
