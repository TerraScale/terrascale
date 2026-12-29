using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed partial class AppTickStore(DocumentEngine engine, HostingDatabase database, TimeProvider time)
{
    public const string Collection = "hosted_app_ticks";
    public const int DefaultMaxAttempts = 3;

    private static readonly JsonElement TerminalStates = JsonSerializer.SerializeToElement(
        new[] { AppTickStates.Succeeded, AppTickStates.Failed });

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("tenant_id", FieldType.Text, MaxLength: 128),
                new FieldDefinition("cron", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                new FieldDefinition("slot_at", FieldType.Whole, Required: true),
                new FieldDefinition("state", FieldType.Text, Required: true, MaxLength: 16, AllowedValues: AppTickStates.All),
                new FieldDefinition("attempts", FieldType.Whole, Required: true),
                new FieldDefinition("owner", FieldType.Text, MaxLength: 128),
                new FieldDefinition("lease_token", FieldType.Text, MaxLength: 64),
                new FieldDefinition("lease_until", FieldType.Whole),
                new FieldDefinition("finished_at", FieldType.Whole),
                new FieldDefinition("last_error", FieldType.Text, MaxLength: 2048),
            ],
            [
                new IndexDefinition("hosted_app_ticks_project", ["project_id"]),
                new IndexDefinition("hosted_app_ticks_app_slot", ["app_id", "slot_at"]),
                new IndexDefinition("hosted_app_ticks_slot", ["slot_at"]),
                new IndexDefinition("hosted_app_ticks_state_lease", ["state", "lease_until"]),
            ]);

    public static string TickId(AppKey app, string cron, DateTimeOffset slot, string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(cron);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var material = string.IsNullOrEmpty(tenantId)
            ? $"{app.Id}\n{cron}\n{slot.ToUnixTimeMilliseconds()}"
            : $"{app.Id}\n{tenantId}\n{cron}\n{slot.ToUnixTimeMilliseconds()}";
        SHA256.HashData(Encoding.UTF8.GetBytes(material), hash);
        return string.Concat("t", Convert.ToHexStringLower(hash[..20]));
    }

    public async ValueTask<AppTickClaimOutcome> ClaimAsync(
        AppKey app,
        string cron,
        DateTimeOffset slot,
        TimeSpan leaseDuration,
        string owner,
        int maxAttempts = DefaultMaxAttempts,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (tenantId is { Length: 0 or > 128 })
        {
            return HostFailure.Invalid("Tenant id must be 1 to 128 characters.");
        }

        if (!AppQueueFormat.IsValidQueueName(cron))
        {
            return HostFailure.Invalid("Cron name is invalid.");
        }

        if (leaseDuration < TimeSpan.FromSeconds(1))
        {
            return HostFailure.Invalid("Lease duration must be at least 1 second.");
        }

        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 128)
        {
            return HostFailure.Invalid("Owner must be 1 to 128 characters.");
        }

        if (maxAttempts < 1 || maxAttempts > 100)
        {
            return HostFailure.Invalid("maxAttempts must be between 1 and 100.");
        }

        var id = TickId(app, cron, slot, tenantId);
        var nowMs = NowMs();
        var leaseToken = AppQueueFormat.NewLeaseToken();
        var leaseUntilMs = nowMs + AppQueueFormat.CeilMilliseconds(leaseDuration);
        var doc = new JsonObject
        {
            ["project_id"] = app.ProjectId,
            ["app_id"] = app.Id,
            ["tenant_id"] = tenantId,
            ["cron"] = cron,
            ["slot_at"] = slot.ToUnixTimeMilliseconds(),
            ["state"] = AppTickStates.Running,
            ["attempts"] = 1,
            ["owner"] = owner,
            ["lease_token"] = leaseToken,
            ["lease_until"] = leaseUntilMs,
            ["finished_at"] = null,
            ["last_error"] = null,
        };

        var inserted = await engine.InsertDocumentAsync(
            database.DatabaseKey,
            Collection,
            JsonSerializer.SerializeToElement(doc),
            explicitId: id,
            cancellationToken).ConfigureAwait(false);

        return inserted switch
        {
            StoredDocument saved when TryRead(saved, out var tick) => new AppTickClaimed(tick, Recovered: false),
            StoredDocument => HostFailure.Internal(),
            UniqueConstraintFailure => await TryRecoverSlotAsync(id, leaseDuration, owner, maxAttempts, cancellationToken).ConfigureAwait(false),
            ForeignKeyFailure => HostFailure.Missing("The application was not found."),
            EngineValidationFailure => HostFailure.Invalid("Cron tick claim is invalid."),
            CollectionNotFound or DocumentNotFound or StorageFailure => HostFailure.Unavailable("Tick storage is unavailable."),
        };
    }

    public async ValueTask<AppTickExtendOutcome> ExtendLeaseAsync(
        string id,
        string leaseToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken) || leaseDuration < TimeSpan.FromSeconds(1))
        {
            return HostFailure.Invalid("Tick id, lease token, and a lease duration of at least 1 second are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveTickLease active)
        {
            return loaded switch
            {
                AppTickLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveTickLease => HostFailure.Internal(),
            };
        }

        var leaseUntilMs = active.NowMs + AppQueueFormat.CeilMilliseconds(leaseDuration);
        var patch = new JsonObject { ["lease_until"] = leaseUntilMs };
        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Tick.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppTickExtended(id, leaseToken, DateTimeOffset.FromUnixTimeMilliseconds(leaseUntilMs)),
            PreconditionFailed or DocumentNotFound => new AppTickLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Tick lease extension is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Tick storage is unavailable."),
        };
    }

    public async ValueTask<AppTickCompleteOutcome> CompleteAsync(
        string id,
        string leaseToken,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken))
        {
            return HostFailure.Invalid("Tick id and lease token are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveTickLease active)
        {
            return loaded switch
            {
                AppTickLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveTickLease => HostFailure.Internal(),
            };
        }

        var patch = new JsonObject
        {
            ["state"] = AppTickStates.Succeeded,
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
            FormatVersion(active.Tick.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppTickCompleted(id),
            PreconditionFailed or DocumentNotFound => new AppTickLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Tick completion is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Tick storage is unavailable."),
        };
    }

    public async ValueTask<AppTickFailOutcome> FailAsync(
        string id,
        string leaseToken,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id) || string.IsNullOrEmpty(leaseToken))
        {
            return HostFailure.Invalid("Tick id and lease token are required.");
        }

        var loaded = await LoadActiveLeaseAsync(id, leaseToken, cancellationToken).ConfigureAwait(false);
        if (loaded is not ActiveTickLease active)
        {
            return loaded switch
            {
                AppTickLeaseLost lost => lost,
                HostFailure failure => failure,
                ActiveTickLease => HostFailure.Internal(),
            };
        }

        var truncated = error is null ? active.Tick.LastError : AppQueueFormat.TruncateError(error);
        var patch = new JsonObject
        {
            ["state"] = AppTickStates.Failed,
            ["lease_token"] = null,
            ["lease_until"] = null,
            ["finished_at"] = active.NowMs,
            ["last_error"] = truncated,
        };

        var updated = await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            Collection,
            id,
            JsonSerializer.SerializeToElement(patch),
            partial: true,
            FormatVersion(active.Tick.UpdatedAt),
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            StoredDocument => new AppTickFailed(id, truncated),
            PreconditionFailed or DocumentNotFound => new AppTickLeaseLost(id),
            EngineValidationFailure => HostFailure.Invalid("Tick failure update is invalid."),
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure =>
                HostFailure.Unavailable("Tick storage is unavailable."),
        };
    }

    private readonly record struct ActiveTickLease(AppTickRecord Tick, long NowMs);
    private readonly union LoadLeaseOutcome(ActiveTickLease, AppTickLeaseLost, HostFailure);

    private long NowMs() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string FormatVersion(DateTimeOffset updatedAt) =>
        updatedAt.ToString("O", CultureInfo.InvariantCulture);
}
