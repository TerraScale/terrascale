using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed partial class QueueHandle<T>
{
    private const int MaxScanRounds = 4;

    private const int MaxEnqueueAttempts = 3;

    private static readonly IReadOnlyList<string> LeaseFields = [QueueRecordFormat.LeaseOwner, QueueRecordFormat.LeaseId];

    private readonly JsonTypeInfo<T> _payloadTypeInfo;
    private readonly ITerraScaleDocumentCodec<T>? _codec;

    internal QueueHandle(QueueClient client, string name, JsonTypeInfo<T> payloadTypeInfo, ITerraScaleDocumentCodec<T>? codec = null)
    {
        if (!QueueRecordFormat.IsValidQueueName(name))
        {
            throw new ArgumentException(
                $"Queue name must be 1 to {QueueRecordFormat.MaxNameLength} characters of letters, digits, '_', '-', '.' or ':'.",
                nameof(name));
        }
        Client = client;
        Name = name;
        _payloadTypeInfo = payloadTypeInfo;
        _codec = codec;
    }

    public QueueClient Client { get; }

    public string Name { get; }

    public string Tenant => Client.Tenant;

    private QueueOptions Options => Client.Options;

    private CollectionClient Store => Client.Store;

    private readonly record struct ClaimSkipped;

    private readonly union ClaimOutcome(QueueLease<T>, ClaimSkipped, ApiFailure);

    public async Task<EnqueueOutcome> EnqueueAsync(T payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new EnqueueOptions();
        var key = options.IdempotencyKey;
        if (key is not null && !QueueRecordFormat.IsValidKey(key))
        {
            throw new ArgumentException($"Idempotency key must be 1 to {QueueRecordFormat.MaxKeyLength} characters without newlines.", nameof(options));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Delay, TimeSpan.Zero, nameof(options));
        var maxAttempts = options.MaxAttempts ?? Options.MaxAttempts;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1, nameof(options));
        var id = key is null ? null : QueueRecordFormat.DocumentIdFor(Tenant, Name, key);
        EnqueueOutcome outcome = (ApiFailure)new Conflict(ApiErrorCodes.Conflict, "Enqueue did not complete.");
        for (var attempt = 0; attempt < MaxEnqueueAttempts; attempt++)
        {
            var now = NowMs();
            var visibleAt = now + CeilMilliseconds(options.Delay);
            var inserted = await Store.SendDocumentAsync<InsertDocumentOutcome>(
                HttpMethod.Post,
                Store.DocumentsPath,
                EnqueueContent(id, key, payload, maxAttempts, now, visibleAt),
                static body => body,
                cancellationToken).ConfigureAwait(false);
            outcome = await ResolveInsertAsync(inserted, id, key, visibleAt, cancellationToken).ConfigureAwait(false);
            if (!IsVanishedDuplicate(outcome))
            {
                return outcome;
            }
        }
        return outcome;
    }

    public async Task<LeaseOutcome<T>> LeaseAsync(TimeSpan? visibilityTimeout = null, CancellationToken cancellationToken = default) =>
        Single(await LeaseManyAsync(1, visibilityTimeout, cancellationToken).ConfigureAwait(false), Name);

    public async Task<LeaseBatchOutcome<T>> LeaseManyAsync(
        int maxMessages,
        TimeSpan? visibilityTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxMessages, 100);
        var timeout = visibilityTimeout ?? Options.VisibilityTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromSeconds(1), nameof(visibilityTimeout));
        var leased = new List<QueueLease<T>>(maxMessages);
        var limit = Math.Max(Options.ScanLimit, maxMessages);
        for (var round = 0; round < MaxScanRounds && leased.Count < maxMessages; round++)
        {
            var now = NowMs();
            var (items, scanFailure) = Split(await Store.QueryAsync(ScanRequest(now, limit), cancellationToken).ConfigureAwait(false));
            if (scanFailure is { } failure)
            {
                return leased.Count > 0 ? leased : failure;
            }
            if (items is not { Count: > 0 } candidates)
            {
                break;
            }
            var start = round == 0 ? 0 : Random.Shared.Next(candidates.Count);
            for (var i = 0; i < candidates.Count && leased.Count < maxMessages; i++)
            {
                if (!QueueRecord.TryRead(candidates[(start + i) % candidates.Count], out var record) || !InScope(record))
                {
                    continue;
                }
                var claim = await ClaimAsync(record, now, timeout, cancellationToken).ConfigureAwait(false);
                if (Collect(claim, leased) is { } claimFailure)
                {
                    return leased.Count > 0 ? leased : claimFailure;
                }
            }
            if (candidates.Count < limit)
            {
                break;
            }
        }
        return leased;
    }

    public async Task<ExtendLeaseOutcome<T>> ExtendLeaseAsync(
        QueueLease<T> lease,
        TimeSpan? visibilityTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        var timeout = visibilityTimeout ?? Options.VisibilityTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromSeconds(1), nameof(visibilityTimeout));
        var expiresAt = NowMs() + CeilMilliseconds(timeout);
        var updated = await Store.UpdateAsync(
            lease.Id,
            new JsonObject { [QueueRecordFormat.VisibleAt] = expiresAt },
            new UpdateOptions { ExpectedUpdatedAt = lease.Version },
            cancellationToken).ConfigureAwait(false);
        return updated switch
        {
            StoredDocument document => lease with { ExpiresAt = FromMs(expiresAt), Version = document.UpdatedAt },
            ApiFailure failure when IsStale(failure) => new QueueLeaseLost(lease.Id),
            ApiFailure failure => failure,
        };
    }

    public Task<CountDocumentsOutcome> CountAsync(QueueMessageState state, CancellationToken cancellationToken = default) =>
        Store.CountAsync(Filter.And(ScopeFilter(), Filter.Eq(QueueRecordFormat.State, StateName(state))), cancellationToken);

    private async Task<ClaimOutcome> ClaimAsync(QueueRecord record, long now, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (record.Attempts >= record.MaxAttempts)
        {
            var exhausted = await DeadLetterRecordAsync(
                record.Id,
                record.Version,
                QueueRecordFormat.ReasonMaxAttempts,
                record.LastError,
                cancellationToken).ConfigureAwait(false);
            return Skip(exhausted);
        }
        var expiresAt = now + CeilMilliseconds(timeout);
        var leaseId = Guid.NewGuid().ToString("N");
        var patch = new JsonObject
        {
            [QueueRecordFormat.State] = QueueRecordFormat.Leased,
            [QueueRecordFormat.Attempts] = record.Attempts + 1,
            [QueueRecordFormat.VisibleAt] = expiresAt,
            [QueueRecordFormat.LeaseOwner] = Options.ConsumerId,
            [QueueRecordFormat.LeaseId] = leaseId,
        };
        var updated = await Store.UpdateAsync(record.Id, patch, new UpdateOptions { ExpectedUpdatedAt = record.Version }, cancellationToken)
            .ConfigureAwait(false);
        if (updated is not StoredDocument document)
        {
            return Skip(updated);
        }
        if (!TryDecode(record.Payload, out var payload, out var error))
        {
            var poisoned = await DeadLetterRecordAsync(
                record.Id,
                document.UpdatedAt,
                QueueRecordFormat.ReasonInvalidPayload,
                error,
                cancellationToken).ConfigureAwait(false);
            return Skip(poisoned);
        }
        return new QueueLease<T>(
            record.Id,
            record.Tenant,
            record.Queue,
            record.Key,
            payload,
            record.Attempts + 1,
            record.MaxAttempts,
            FromMs(record.EnqueuedAtMs),
            FromMs(expiresAt),
            leaseId,
            document.UpdatedAt,
            record.LastError);
    }

    private Task<UpdateDocumentOutcome> DeadLetterRecordAsync(
        string id,
        DateTimeOffset version,
        string reason,
        string? error,
        CancellationToken cancellationToken)
    {
        var patch = new JsonObject
        {
            [QueueRecordFormat.State] = QueueRecordFormat.Dead,
            [QueueRecordFormat.DeadReason] = reason,
            [QueueRecordFormat.FinishedAt] = NowMs(),
        };
        if (error is not null)
        {
            patch[QueueRecordFormat.LastError] = QueueRecordFormat.Truncate(error);
        }
        return Store.UpdateAsync(id, patch, new UpdateOptions { ExpectedUpdatedAt = version, Unset = LeaseFields }, cancellationToken);
    }

    private async Task<EnqueueOutcome> ResolveInsertAsync(
        InsertDocumentOutcome inserted,
        string? id,
        string? key,
        long visibleAt,
        CancellationToken cancellationToken) =>
        inserted switch
        {
            StoredDocument document => new QueueEnqueued(document.Id, key, FromMs(visibleAt)),
            ApiFailure failure when id is not null && key is not null && IsDuplicate(failure) =>
                await ReadDuplicateAsync(id, key, cancellationToken).ConfigureAwait(false),
            ApiFailure failure => failure,
        };

    private async Task<EnqueueOutcome> ReadDuplicateAsync(string id, string key, CancellationToken cancellationToken)
    {
        var existing = await Store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return existing switch
        {
            StoredDocument document when QueueRecord.TryRead(document, out var record) && InScope(record) && record.Key == key =>
                new QueueDuplicate(id, key, ParseState(record.State), record.Attempts),
            StoredDocument => (ApiFailure)new Conflict(ApiErrorCodes.Conflict, $"Document '{id}' exists but is not a message of queue '{Name}' for this key."),
            ApiFailure failure => failure,
        };
    }

    private HttpContent EnqueueContent(string? id, string? key, T payload, int maxAttempts, long now, long visibleAt) =>
        SdkTransport.WriteJson(_payloadTypeInfo.Options, writer =>
        {
            writer.WriteStartObject();
            if (id is not null)
            {
                writer.WriteString("id", id);
            }
            writer.WriteNumber(QueueRecordFormat.Format, QueueRecordFormat.Version);
            writer.WriteString(QueueRecordFormat.Tenant, Tenant);
            writer.WriteString(QueueRecordFormat.Queue, Name);
            writer.WriteString(QueueRecordFormat.Key, key);
            writer.WriteString(QueueRecordFormat.State, QueueRecordFormat.Ready);
            writer.WritePropertyName(QueueRecordFormat.Payload);
            if (payload is null)
            {
                writer.WriteNullValue();
            }
            else if (_codec is not null)
            {
                _codec.Write(writer, payload);
            }
            else
            {
                JsonSerializer.Serialize(writer, payload, _payloadTypeInfo);
            }
            writer.WriteNumber(QueueRecordFormat.Attempts, 0);
            writer.WriteNumber(QueueRecordFormat.MaxAttempts, maxAttempts);
            writer.WriteNumber(QueueRecordFormat.EnqueuedAt, now);
            writer.WriteNumber(QueueRecordFormat.VisibleAt, visibleAt);
            writer.WriteEndObject();
        });

    private bool TryDecode(JsonElement element, out T payload, out string? error)
    {
        try
        {
            if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                payload = JsonSerializer.Deserialize("null"u8, _payloadTypeInfo)!;
            }
            else if (_codec is not null)
            {
                payload = TypedDocumentReader.ReadValue(JsonMarshal.GetRawUtf8Value(element), _payloadTypeInfo, _codec)!;
            }
            else
            {
                payload = element.Deserialize(_payloadTypeInfo)!;
            }
            error = null;
            return true;
        }
        catch (JsonException exception)
        {
            payload = default!;
            error = exception.Message;
            return false;
        }
        catch (NotSupportedException exception)
        {
            payload = default!;
            error = exception.Message;
            return false;
        }
    }

    private QueryRequest ScanRequest(long now, int limit) =>
        new(
            Filter.And(
                ScopeFilter(),
                Filter.In(QueueRecordFormat.State, QueueRecordFormat.Ready, QueueRecordFormat.Leased),
                Filter.Lte(QueueRecordFormat.VisibleAt, now)),
            [new SortSpec(QueueRecordFormat.VisibleAt)],
            Limit: limit)
        {
            IncludeTotal = false,
        };

    private FilterNode ScopeFilter() =>
        Filter.And(Filter.Eq(QueueRecordFormat.Tenant, Tenant), Filter.Eq(QueueRecordFormat.Queue, Name));

    private bool InScope(QueueRecord record) =>
        string.Equals(record.Tenant, Tenant, StringComparison.Ordinal) && string.Equals(record.Queue, Name, StringComparison.Ordinal);

    private void ValidateLease(QueueLease<T> lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CheckScope(lease.Tenant, lease.Queue, lease.Version, nameof(lease));
    }

    private void ValidateDeadLetter(QueueDeadLetter letter)
    {
        ArgumentNullException.ThrowIfNull(letter);
        CheckScope(letter.Tenant, letter.Queue, letter.Version, nameof(letter));
    }

    private void CheckScope(string tenant, string queue, DateTimeOffset version, string parameter)
    {
        if (tenant != Tenant || queue != Name || version == default)
        {
            throw new ArgumentException("A versioned record from this tenant and queue is required.", parameter);
        }
    }

    private static long CeilMilliseconds(TimeSpan delay) =>
        delay.Ticks / TimeSpan.TicksPerMillisecond + (delay.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);

    private long NowMs() => Client.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private static bool IsStale(ApiFailure failure) =>
        failure.Code is ApiErrorCodes.PreconditionFailed or ApiErrorCodes.DocumentNotFound
        || failure.StatusCode is 404 or 412;

    private static bool IsDuplicate(ApiFailure failure) =>
        failure.StatusCode == 409 || failure.Code is ApiErrorCodes.UniqueViolation or ApiErrorCodes.Conflict;

    private static bool IsVanishedDuplicate(EnqueueOutcome outcome) =>
        outcome is ApiFailure failure && failure.Code == ApiErrorCodes.DocumentNotFound;

    private static (IReadOnlyList<StoredDocument>? Items, ApiFailure? Failure) Split(QueryDocumentsOutcome outcome) => outcome switch
    {
        QueryResponse response => (response.Items, null),
        ApiFailure failure => (null, failure),
    };

    private static ClaimOutcome Skip(UpdateDocumentOutcome outcome) => outcome switch
    {
        StoredDocument => new ClaimSkipped(),
        ApiFailure failure when IsStale(failure) => new ClaimSkipped(),
        ApiFailure failure => failure,
    };

    private static ApiFailure? Collect(ClaimOutcome claim, List<QueueLease<T>> leased)
    {
        switch (claim)
        {
            case QueueLease<T> lease:
                leased.Add(lease);
                return null;
            case ClaimSkipped:
                return null;
            case ApiFailure failure:
                return failure;
        }
        return null;
    }

    private static LeaseOutcome<T> Single(LeaseBatchOutcome<T> batch, string queue) => batch switch
    {
        IReadOnlyList<QueueLease<T>> { Count: > 0 } leases => leases[0],
        IReadOnlyList<QueueLease<T>> => new QueueEmpty(queue),
        ApiFailure failure => failure,
    };

    internal static string StateName(QueueMessageState state) => state switch
    {
        QueueMessageState.Ready => QueueRecordFormat.Ready,
        QueueMessageState.Leased => QueueRecordFormat.Leased,
        QueueMessageState.Done => QueueRecordFormat.Done,
        QueueMessageState.Dead => QueueRecordFormat.Dead,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    internal static QueueMessageState ParseState(string state) => state switch
    {
        QueueRecordFormat.Leased => QueueMessageState.Leased,
        QueueRecordFormat.Done => QueueMessageState.Done,
        QueueRecordFormat.Dead => QueueMessageState.Dead,
        _ => QueueMessageState.Ready,
    };
}
