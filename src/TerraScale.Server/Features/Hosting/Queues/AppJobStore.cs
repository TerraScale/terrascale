using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppJobStore(DocumentEngine engine, HostingDatabase database, TimeProvider time, AppJobOptions? options = null, ILogger<AppJobStore>? logger = null)
{
    public const string Collection = "hosted_app_jobs";

    private const int MaxScanRounds = 4;
    private const int MaxCancelAttempts = 4;
    private const int StripeCount = 64;
    private const int PruneBatchLimit = 1_000;
    private const int PruneChunkSize = 250;

    private static readonly TimeSpan SucceededRetention = TimeSpan.FromHours(24);
    private static readonly TimeSpan FailedRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private static readonly JsonElement PendingStates = JsonSerializer.SerializeToElement(
        new[] { AppJobStates.Scheduled, AppJobStates.Running });

    private static readonly JsonElement SucceededState = JsonSerializer.SerializeToElement(AppJobStates.Succeeded);

    private static readonly JsonElement FailedOrCancelledStates = JsonSerializer.SerializeToElement(
        new[] { AppJobStates.Failed, AppJobStates.Cancelled });

    private readonly AppJobOptions _options = options ?? new AppJobOptions();
    private readonly SemaphoreSlim[] _scheduleStripes = CreateStripes();
    private long _nextPruneAtMs;
    private int _pruning;

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("tenant_id", FieldType.Text, MaxLength: 128),
                new FieldDefinition("export", FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition("payload", FieldType.Json),
                new FieldDefinition("due_at", FieldType.Whole, Required: true),
                new FieldDefinition("state", FieldType.Text, Required: true, MaxLength: 16, AllowedValues: AppJobStates.All),
                new FieldDefinition("attempts", FieldType.Whole, Required: true),
                new FieldDefinition("max_attempts", FieldType.Whole, Required: true),
                new FieldDefinition("lease_token", FieldType.Text, MaxLength: 64),
                new FieldDefinition("lease_until", FieldType.Whole),
                new FieldDefinition("dedupe", FieldType.Text, MaxLength: 512),
                new FieldDefinition("last_error", FieldType.Text, MaxLength: 2048),
                new FieldDefinition("finished_at", FieldType.Whole),
                new FieldDefinition("traceparent", FieldType.Text, MaxLength: 128),
            ],
            [
                new IndexDefinition("hosted_app_jobs_project", ["project_id"]),
                new IndexDefinition("hosted_app_jobs_app_state", ["app_id", "state"]),
                new IndexDefinition("hosted_app_jobs_state_due", ["state", "due_at"]),
                new IndexDefinition("hosted_app_jobs_state_finished", ["state", "finished_at"]),
            ]);

    public static string DedupeId(AppKey key, string dedupe, string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(dedupe);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var material = string.IsNullOrEmpty(tenantId) ? $"{key.Id}\n{dedupe}" : $"{key.Id}\n{tenantId}\n{dedupe}";
        SHA256.HashData(Encoding.UTF8.GetBytes(material), hash);
        return string.Concat("j", Convert.ToHexStringLower(hash[..20]));
    }

    public ValueTask<AppJobScheduleOutcome> ScheduleAsync(
        AppKey key,
        string export,
        JsonElement payload,
        DateTimeOffset dueAt,
        string? dedupeKey = null,
        int? maxAttempts = null,
        string? tenantId = null,
        CancellationToken cancellationToken = default) =>
        ScheduleAsync(key, export, payload, dueAt, dedupeKey, maxAttempts, tenantId, traceparent: null, cancellationToken);

    public async ValueTask<AppJobScheduleOutcome> ScheduleAsync(
        AppKey key,
        string export,
        JsonElement payload,
        DateTimeOffset dueAt,
        string? dedupeKey,
        int? maxAttempts,
        string? tenantId,
        string? traceparent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (tenantId is { Length: 0 or > 128 })
        {
            return HostFailure.Invalid("Job tenantId is invalid.");
        }

        if (traceparent is { Length: > 128 })
        {
            traceparent = null;
        }

        if (!AppExportNames.IsValid(export))
        {
            return HostFailure.Invalid("Job export must match ^[a-z][a-z0-9_]{0,63}$.");
        }

        if (dedupeKey is not null && !AppQueueFormat.IsValidKey(dedupeKey))
        {
            return HostFailure.Invalid($"Dedupe key must be 1 to {AppQueueFormat.MaxKeyLength} characters without newlines.");
        }

        var attemptsLimit = maxAttempts ?? _options.DefaultMaxAttempts;
        if (attemptsLimit < 1 || attemptsLimit > 100)
        {
            return HostFailure.Invalid("Job maxAttempts must be between 1 and 100.");
        }

        if (payload.ValueKind != JsonValueKind.Undefined && JsonMarshal.GetRawUtf8Value(payload).Length > _options.MaxPayloadBytes)
        {
            return HostFailure.Invalid($"Job payload exceeds {_options.MaxPayloadBytes} bytes.");
        }

        var now = time.GetUtcNow();
        if (dueAt > now + _options.MaxDelay)
        {
            return HostFailure.Invalid("Job schedule delay exceeds the maximum allowed window.");
        }

        var dueMs = Math.Max(0L, dueAt.ToUnixTimeMilliseconds());
        var explicitId = dedupeKey is null ? null : DedupeId(key, dedupeKey, tenantId);

        var gate = Stripe(key.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (explicitId is not null)
            {
                var existing = await TryReadExistingDedupeAsync(key, explicitId, dedupeKey!, cancellationToken).ConfigureAwait(false);
                if (existing is not null)
                {
                    return existing.Value;
                }
            }

            var pending = await CountPendingAsync(key.Id, cancellationToken).ConfigureAwait(false);
            if (pending is HostFailure countFailure)
            {
                return countFailure;
            }

            if (pending is long count && count >= _options.MaxPendingPerApp)
            {
                return new AppJobLimitExceeded(key.Id, _options.MaxPendingPerApp);
            }

            var doc = new JsonObject
            {
                ["project_id"] = key.ProjectId,
                ["app_id"] = key.Id,
                ["tenant_id"] = tenantId,
                ["export"] = export,
                ["payload"] = payload.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(payload.GetRawText()),
                ["due_at"] = dueMs,
                ["state"] = AppJobStates.Scheduled,
                ["attempts"] = 0,
                ["max_attempts"] = attemptsLimit,
                ["lease_token"] = null,
                ["lease_until"] = null,
                ["dedupe"] = dedupeKey,
                ["last_error"] = null,
                ["finished_at"] = null,
                ["traceparent"] = traceparent,
            };

            var inserted = await engine.InsertDocumentAsync(
                database.DatabaseKey,
                Collection,
                JsonSerializer.SerializeToElement(doc),
                explicitId,
                cancellationToken).ConfigureAwait(false);

            return inserted switch
            {
                StoredDocument saved => new AppJobScheduled(saved.Id, DateTimeOffset.FromUnixTimeMilliseconds(dueMs)),
                UniqueConstraintFailure when explicitId is not null && dedupeKey is not null =>
                    await ResolveDuplicateAsync(key, explicitId, dedupeKey, cancellationToken).ConfigureAwait(false),
                UniqueConstraintFailure => HostFailure.Conflict("The job already exists."),
                ForeignKeyFailure => HostFailure.Missing("The application was not found."),
                EngineValidationFailure => HostFailure.Invalid("The job request is invalid."),
                CollectionNotFound or DocumentNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<AppJobGetOutcome> GetAsync(AppKey key, string id, string? tenantId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(id))
        {
            return HostFailure.Invalid("Job id is invalid.");
        }

        var found = await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return found switch
        {
            StoredDocument doc when TryRead(doc, out var record) && OwnedBy(record, key, tenantId) => record,
            StoredDocument => new AppJobNotFound(id),
            DocumentNotFound => new AppJobNotFound(id),
            EngineValidationFailure => HostFailure.Invalid("Job id is invalid."),
            CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    public async ValueTask<AppJobCancelOutcome> CancelAsync(AppKey key, string id, string? tenantId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(id))
        {
            return HostFailure.Invalid("Job id is invalid.");
        }

        for (var attempt = 0; attempt < MaxCancelAttempts; attempt++)
        {
            var found = await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (found is not StoredDocument doc)
            {
                return found switch
                {
                    DocumentNotFound => new AppJobNotFound(id),
                    EngineValidationFailure => HostFailure.Invalid("Job id is invalid."),
                    CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
                    StoredDocument => HostFailure.Internal(),
                };
            }

            if (!TryRead(doc, out var record) || !OwnedBy(record, key, tenantId))
            {
                return new AppJobNotFound(id);
            }

            if (record.State == AppJobStates.Cancelled)
            {
                return new AppJobCancelled(id, AlreadyCancelled: true);
            }

            if (record.State is AppJobStates.Succeeded or AppJobStates.Failed)
            {
                return new AppJobNotCancellable(id, record.State);
            }

            var patch = new JsonObject
            {
                ["state"] = AppJobStates.Cancelled,
                ["lease_token"] = null,
                ["lease_until"] = null,
                ["finished_at"] = NowMs(),
            };

            var updated = await engine.UpdateDocumentConditionalAsync(
                database.DatabaseKey,
                Collection,
                id,
                JsonSerializer.SerializeToElement(patch),
                partial: true,
                FormatVersion(doc.UpdatedAt),
                cancellationToken).ConfigureAwait(false);

            switch (updated)
            {
                case StoredDocument:
                    return new AppJobCancelled(id, AlreadyCancelled: false);
                case PreconditionFailed:
                    continue;
                case DocumentNotFound:
                    return new AppJobNotFound(id);
                case EngineValidationFailure:
                    return HostFailure.Invalid("Job could not be cancelled.");
                case UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure:
                    return HostFailure.Unavailable("Job storage is unavailable.");
            }
        }

        return HostFailure.Conflict("The job changed while cancelling. Try again.");
    }

    private readonly record struct ClaimSkip;
    private readonly union SingleClaimOutcome(AppJobRecord, ClaimSkip, HostFailure);
    private readonly union CountPendingOutcome(long, HostFailure);
    private readonly record struct ActiveJobLease(AppJobRecord Record, long NowMs);
    private readonly union LoadLeaseOutcome(ActiveJobLease, AppJobLeaseLost, HostFailure);

    private async ValueTask<AppJobScheduleOutcome?> TryReadExistingDedupeAsync(
        AppKey key,
        string id,
        string dedupeKey,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return existing switch
        {
            StoredDocument doc when TryRead(doc, out var record) && OwnedBy(record, key) && record.Dedupe == dedupeKey =>
                new AppJobDuplicate(record),
            StoredDocument => HostFailure.Conflict("The job id conflicts with an existing record."),
            DocumentNotFound => null,
            EngineValidationFailure => HostFailure.Invalid("Dedupe key is invalid."),
            CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    private async ValueTask<AppJobScheduleOutcome> ResolveDuplicateAsync(
        AppKey key,
        string id,
        string dedupeKey,
        CancellationToken cancellationToken) =>
        await TryReadExistingDedupeAsync(key, id, dedupeKey, cancellationToken).ConfigureAwait(false)
        ?? HostFailure.Conflict("The job already exists.");

    private async ValueTask<CountPendingOutcome> CountPendingAsync(string appId, CancellationToken cancellationToken)
    {
        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(appId)),
                new FilterNode(FilterOperator.In, "state", PendingStates),
            ]);
        var counted = await engine.CountDocumentsAsync(database.DatabaseKey, Collection, where, cancellationToken)
            .ConfigureAwait(false);
        return counted switch
        {
            long count => count,
            EngineValidationFailure => HostFailure.Invalid("Job count failed."),
            CollectionNotFound or StorageFailure => HostFailure.Unavailable("Job storage is unavailable."),
        };
    }

    private long NowMs() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string FormatVersion(DateTimeOffset updatedAt) =>
        updatedAt.ToString("O", CultureInfo.InvariantCulture);

    private static bool OwnedBy(AppJobRecord record, AppKey key, string? tenantId = null) =>
        string.Equals(record.ProjectId, key.ProjectId, StringComparison.Ordinal)
        && string.Equals(record.AppId, key.Id, StringComparison.Ordinal)
        && (tenantId is null || string.Equals(record.TenantId, tenantId, StringComparison.Ordinal));

    private SemaphoreSlim Stripe(string appId) =>
        _scheduleStripes[(uint)StringComparer.Ordinal.GetHashCode(appId) % StripeCount];

    private static SemaphoreSlim[] CreateStripes()
    {
        var stripes = new SemaphoreSlim[StripeCount];
        for (var i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new SemaphoreSlim(1, 1);
        }

        return stripes;
    }
}
