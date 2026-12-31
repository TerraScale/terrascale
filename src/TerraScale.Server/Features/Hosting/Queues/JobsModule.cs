using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed class JobsModule(AppJobStore store, TimeProvider time, ReplicationCoordinator coordinator, HostingDatabase database, DocumentEngine engine, AppLogStream logs) : IAppHostModule
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<AppKey, DateTimeOffset> _notices = new();
    public string Name => "ts_jobs";

    public async ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request.Meta.ValueKind != JsonValueKind.Object)
            {
                return HostFailure.Invalid("Request metadata must be a JSON object.");
            }

            if (invocation.Key.Preview is not null && request.Op != "schedule")
            {
                return HostFailure.Missing("Job not found.");
            }
            return request.Op switch
            {
                "schedule" => await ScheduleAsync(invocation, request.Meta, cancellationToken).ConfigureAwait(false),
                "cancel" => await CancelAsync(invocation, request.Meta, cancellationToken).ConfigureAwait(false),
                "get" => await GetAsync(invocation, request.Meta, cancellationToken).ConfigureAwait(false),
                _ => HostFailure.Invalid("Unsupported ts_jobs operation."),
            };
        }
        catch (OperationCanceledException)
        {
            return HostFailure.Timeout();
        }
        catch
        {
            return HostFailure.Internal();
        }
    }

    private async ValueTask<HostCallResult> ScheduleAsync(
        AppInvocation invocation,
        JsonElement meta,
        CancellationToken cancellationToken)
    {
        var export = ReadString(meta, "export");
        if (string.IsNullOrEmpty(export))
        {
            return HostFailure.Invalid("schedule requires an export name.");
        }

        if (!TryReadDueAt(meta, time.GetUtcNow(), out var dueAt, out var dueError))
        {
            return HostFailure.Invalid(dueError);
        }

        var dedupeKey = ReadOptionalString(meta, "dedupeKey", out var dedupeValid);
        if (!dedupeValid)
        {
            return HostFailure.Invalid("dedupeKey must be a string.");
        }

        int? maxAttempts = null;
        if (meta.TryGetProperty("maxAttempts", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (maxElement.ValueKind != JsonValueKind.Number || !maxElement.TryGetInt32(out var parsedMax))
            {
                return HostFailure.Invalid("maxAttempts must be an integer.");
            }

            maxAttempts = parsedMax;
        }

        var payload = meta.TryGetProperty("payload", out var payloadElement)
            ? payloadElement
            : JsonSerializer.SerializeToElement<object?>(null);

        if (!TryResolveTenant(invocation, out var tenantId, out var tenantError))
        {
            return tenantError!;
        }

        if (invocation.Key.Preview is not null)
        {
            var now = time.GetUtcNow();
            if (_notices.Count >= 1024)
            {
                foreach (var item in _notices.Where(item => item.Value < now))
                {
                    _notices.TryRemove(item.Key, out _);
                }
            }
            if (_notices.TryAdd(invocation.Key, now + AppRolloutLimits.PreviewLifetime))
            {
                logs.RecordGuestLine(invocation.Key, AppLogLevel.Info, "Jobs do not run in previews.", null, invocation.Id, invocation.Version);
            }
            return new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = Guid.NewGuid().ToString("N"), dueAt = dueAt.ToString("O", CultureInfo.InvariantCulture), deduplicated = false },
                ServerJson.Options));
        }
        var slot = coordinator.BeginCommitScope();
        var scheduled = await store.ScheduleAsync(
            invocation.Key,
            export,
            payload,
            dueAt,
            dedupeKey,
            maxAttempts,
            tenantId,
            AppTraceRecorder.OutboundTraceparent(invocation),
            cancellationToken).ConfigureAwait(false);

        if (scheduled is AppJobScheduled)
        {
            AppBookmarks.Record(invocation, slot, database.DatabaseKey, engine);
        }

        return scheduled switch
        {
            AppJobScheduled ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, dueAt = ok.DueAt.ToString("O", CultureInfo.InvariantCulture), deduplicated = false },
                ServerJson.Options)),
            AppJobDuplicate dup => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = dup.Existing.Id, dueAt = dup.Existing.DueAt.ToString("O", CultureInfo.InvariantCulture), deduplicated = true },
                ServerJson.Options)),
            AppJobLimitExceeded limit => HostFailure.Limit($"Pending jobs limit of {limit.Limit} reached."),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> CancelAsync(
        AppInvocation invocation,
        JsonElement meta,
        CancellationToken cancellationToken)
    {
        var id = ReadString(meta, "id");
        if (string.IsNullOrEmpty(id))
        {
            return HostFailure.Invalid("cancel requires a job id.");
        }

        if (!TryResolveTenant(invocation, out var tenantId, out var tenantError))
        {
            return tenantError!;
        }

        var slot = coordinator.BeginCommitScope();
        var cancelled = await store.CancelAsync(invocation.Key, id, tenantId, cancellationToken).ConfigureAwait(false);
        if (cancelled is AppJobCancelled { AlreadyCancelled: false })
        {
            AppBookmarks.Record(invocation, slot, database.DatabaseKey, engine);
        }

        return cancelled switch
        {
            AppJobCancelled ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, cancelled = true, alreadyCancelled = ok.AlreadyCancelled },
                ServerJson.Options)),
            AppJobNotFound => HostFailure.Missing("Job not found."),
            AppJobNotCancellable => HostFailure.Conflict("The job has already finished and cannot be cancelled."),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> GetAsync(
        AppInvocation invocation,
        JsonElement meta,
        CancellationToken cancellationToken)
    {
        var id = ReadString(meta, "id");
        if (string.IsNullOrEmpty(id))
        {
            return HostFailure.Invalid("get requires a job id.");
        }

        if (!TryResolveTenant(invocation, out var tenantId, out var tenantError))
        {
            return tenantError!;
        }

        var found = await store.GetAsync(invocation.Key, id, tenantId, cancellationToken).ConfigureAwait(false);
        return found switch
        {
            AppJobRecord job => new HostAnswer(SerializeJob(job)),
            AppJobNotFound => HostFailure.Missing("Job not found."),
            HostFailure failure => failure,
        };
    }

    private static JsonElement SerializeJob(AppJobRecord job)
    {
        var obj = new JsonObject
        {
            ["id"] = job.Id,
            ["export"] = job.Export,
            ["payload"] = job.Payload.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(job.Payload.GetRawText()),
            ["dueAt"] = job.DueAt.ToString("O", CultureInfo.InvariantCulture),
            ["state"] = job.State,
            ["attempts"] = job.Attempts,
            ["maxAttempts"] = job.MaxAttempts,
            ["createdAt"] = job.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["updatedAt"] = job.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        };
        if (job.Dedupe is not null)
        {
            obj["dedupeKey"] = job.Dedupe;
        }

        if (job.LastError is not null)
        {
            obj["lastError"] = job.LastError;
        }

        if (job.FinishedAt is { } finished)
        {
            obj["finishedAt"] = finished.ToString("O", CultureInfo.InvariantCulture);
        }

        return JsonSerializer.SerializeToElement(obj);
    }

    private static bool TryReadDueAt(JsonElement meta, DateTimeOffset now, out DateTimeOffset dueAt, out string error)
    {
        var hasRunAt = meta.TryGetProperty("runAt", out var runAtEl) && runAtEl.ValueKind != JsonValueKind.Null;
        var hasDelay = meta.TryGetProperty("delaySeconds", out var delayEl) && delayEl.ValueKind != JsonValueKind.Null;
        if (hasRunAt && hasDelay)
        {
            dueAt = default;
            error = "Specify either runAt or delaySeconds, not both.";
            return false;
        }

        if (hasRunAt)
        {
            if (runAtEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(runAtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dueAt))
            {
                error = string.Empty;
                return true;
            }

            if (runAtEl.ValueKind == JsonValueKind.Number && runAtEl.TryGetInt64(out var unixMs) && unixMs >= 0)
            {
                dueAt = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
                error = string.Empty;
                return true;
            }

            dueAt = default;
            error = "runAt must be an ISO-8601 timestamp or Unix milliseconds.";
            return false;
        }

        if (hasDelay)
        {
            if (delayEl.ValueKind != JsonValueKind.Number || !delayEl.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds < 0 || seconds > AppQueueFormat.MaxJobDelaySeconds)
            {
                dueAt = default;
                error = $"delaySeconds must be a number between 0 and {AppQueueFormat.MaxJobDelaySeconds}.";
                return false;
            }

            dueAt = now + TimeSpan.FromSeconds(seconds);
            error = string.Empty;
            return true;
        }

        dueAt = now;
        error = string.Empty;
        return true;
    }

    private static bool TryResolveTenant(AppInvocation invocation, out string? tenantId, out HostFailure? error)
    {
        if (invocation.Manifest.Tenancy is { Required: true })
        {
            if (invocation.Tenant is not { Id: { Length: > 0 } requiredId } || requiredId.Length > 128)
            {
                tenantId = null;
                error = HostFailure.Forbidden("A tenant is required for this job operation.");
                return false;
            }

            tenantId = requiredId;
            error = null;
            return true;
        }

        tenantId = invocation.Tenant is { Id: { Length: > 0 } id } && id.Length <= 128 ? id : null;
        error = null;
        return true;
    }

    private static string? ReadString(JsonElement meta, string property) =>
        meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadOptionalString(JsonElement meta, string property, out bool valid)
    {
        if (meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            valid = true;
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            valid = true;
            return value.GetString();
        }

        valid = false;
        return null;
    }
}
