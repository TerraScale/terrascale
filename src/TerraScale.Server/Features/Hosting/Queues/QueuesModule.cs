using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed class QueuesModule(AppNativeQueues store) : IAppHostModule
{
    public string Name => "ts_queues";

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

            var bytesIn = AppDataAccess.EstimateInputBytes(request);
            return request.Op switch
            {
                "send" => await SendAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                "receive" => await ReceiveAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                "ack" => await AckAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                "retry" => await RetryAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                "deadLetter" => await DeadLetterAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                "extend" => await ExtendAsync(invocation, request.Meta, bytesIn, cancellationToken).ConfigureAwait(false),
                _ => HostFailure.Invalid("Unsupported ts_queues operation."),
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

    private async ValueTask<HostCallResult> SendAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out var maxAttempts, out var error))
        {
            return error!;
        }

        if (!TryReadOptionalSeconds(meta, "delaySeconds", 0, AppQueueFormat.MaxDelaySeconds, out var delaySeconds, out var delayError))
        {
            return HostFailure.Invalid(delayError);
        }

        var dedupeKey = ReadOptionalString(meta, "dedupeKey", out var dedupeValid);
        if (!dedupeValid || dedupeKey is { Length: 0 or > 128 })
        {
            return HostFailure.Invalid("dedupeKey must be a string of 1 to 128 characters.");
        }

        var payload = meta.TryGetProperty("payload", out var payloadElement)
            ? payloadElement
            : JsonSerializer.SerializeToElement<object?>(null);

        if (System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(payload).Length > 256 * 1024)
        {
            return HostFailure.Invalid("Queue payloads cannot exceed 256 KiB.");
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var sent = await store.SendAsync(
            invocation,
            bindingName,
            queue,
            payload,
            delaySeconds is { } d ? TimeSpan.FromSeconds(d) : TimeSpan.Zero,
            dedupeKey,
            tenant,
            maxAttempts,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return sent switch
        {
            AppQueueEnqueued ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, visibleAt = ok.VisibleAt.ToString("O", CultureInfo.InvariantCulture), deduplicated = false },
                ServerJson.Options)),
            AppQueueDuplicate dup => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = dup.Id, deduplicated = true },
                ServerJson.Options)),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> ReceiveAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out _, out var error))
        {
            return error!;
        }

        var max = 1;
        if (meta.TryGetProperty("max", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (maxElement.ValueKind != JsonValueKind.Number || !maxElement.TryGetInt32(out max) || max < 1 || max > AppQueueFormat.MaxReceiveBatch)
            {
                return HostFailure.Invalid($"max must be an integer between 1 and {AppQueueFormat.MaxReceiveBatch}.");
            }
        }

        if (!TryReadOptionalSeconds(meta, "leaseSeconds", 1, AppQueueFormat.MaxLeaseSeconds, out var leaseSeconds, out var leaseError))
        {
            return HostFailure.Invalid(leaseError);
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var received = await store.ReceiveAsync(
            invocation,
            bindingName,
            queue,
            max,
            leaseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            tenant,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return received switch
        {
            AppQueueBatch batch => new HostAnswer(SerializeMessages(batch.Messages)),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> AckAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out _, out var error))
        {
            return error!;
        }

        if (!TryReadIdAndLease(meta, out var id, out var lease, out var leaseError))
        {
            return leaseError!;
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var acked = await store.AckAsync(
            invocation,
            bindingName,
            queue,
            id,
            lease,
            tenant,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return acked switch
        {
            AppQueueAcked ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, acked = true },
                ServerJson.Options)),
            AppQueueLeaseLost => HostFailure.Precondition("The queue message lease is invalid or has expired."),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> RetryAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out _, out var error))
        {
            return error!;
        }

        if (!TryReadIdAndLease(meta, out var id, out var lease, out var leaseError))
        {
            return leaseError!;
        }

        if (!TryReadOptionalSeconds(meta, "delaySeconds", 0, AppQueueFormat.MaxDelaySeconds, out var delaySeconds, out var delayError))
        {
            return HostFailure.Invalid(delayError);
        }

        var reason = ReadOptionalString(meta, "error", out var errorValid);
        if (!errorValid)
        {
            return HostFailure.Invalid("error must be a string.");
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var retried = await store.RetryAsync(
            invocation,
            bindingName,
            queue,
            id,
            lease,
            delaySeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            reason,
            tenant,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return retried switch
        {
            AppQueueRetryScheduled scheduled => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = scheduled.Id, retried = true, attempt = scheduled.Attempt, visibleAt = scheduled.VisibleAt.ToString("O", CultureInfo.InvariantCulture) },
                ServerJson.Options)),
            AppQueueDeadLettered dead => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = dead.Id, retried = false, deadLettered = true, reason = dead.Reason, attempts = dead.Attempts },
                ServerJson.Options)),
            AppQueueLeaseLost => HostFailure.Precondition("The queue message lease is invalid or has expired."),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> DeadLetterAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out _, out var error))
        {
            return error!;
        }

        if (!TryReadIdAndLease(meta, out var id, out var lease, out var leaseError))
        {
            return leaseError!;
        }

        var reason = ReadOptionalString(meta, "reason", out var reasonValid);
        if (!reasonValid)
        {
            return HostFailure.Invalid("reason must be a string.");
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var dead = await store.DeadLetterAsync(
            invocation,
            bindingName,
            queue,
            id,
            lease,
            reason,
            tenant,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return dead switch
        {
            AppQueueDeadLettered ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, deadLettered = true, reason = ok.Reason, attempts = ok.Attempts },
                ServerJson.Options)),
            AppQueueLeaseLost => HostFailure.Precondition("The queue message lease is invalid or has expired."),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> ExtendAsync(
        AppInvocation invocation,
        JsonElement meta,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        if (!TryResolveQueue(invocation, meta, out var queue, out var bindingName, out _, out var error))
        {
            return error!;
        }

        if (!TryReadIdAndLease(meta, out var id, out var lease, out var leaseError))
        {
            return leaseError!;
        }

        if (!TryReadRequiredSeconds(meta, "leaseSeconds", 1, AppQueueFormat.MaxLeaseSeconds, out var leaseSeconds, out var secError))
        {
            return HostFailure.Invalid(secError);
        }

        if (!TryResolveTenant(invocation, out var tenant, out var tenantError))
        {
            return tenantError!;
        }

        var extended = await store.ExtendLeaseAsync(
            invocation,
            bindingName,
            queue,
            id,
            lease,
            TimeSpan.FromSeconds(leaseSeconds),
            tenant,
            bytesIn,
            cancellationToken).ConfigureAwait(false);

        return extended switch
        {
            AppQueueExtended ok => new HostAnswer(JsonSerializer.SerializeToElement(
                new { id = ok.Id, lease = ok.Lease, expiresAt = ok.ExpiresAt.ToString("O", CultureInfo.InvariantCulture) },
                ServerJson.Options)),
            AppQueueLeaseLost => HostFailure.Precondition("The queue message lease is invalid or has expired."),
            HostFailure failure => failure,
        };
    }

    private static bool TryResolveQueue(
        AppInvocation invocation,
        JsonElement meta,
        out string queue,
        out string? bindingName,
        out int? maxAttempts,
        out HostFailure? error)
    {
        queue = ReadString(meta, "queue") ?? string.Empty;
        bindingName = null;
        maxAttempts = null;
        if (!AppQueueFormat.IsValidQueueName(queue))
        {
            error = HostFailure.Invalid($"queue must be 1 to {AppQueueFormat.MaxNameLength} ASCII letters, digits, '_', '-' or ':'.");
            return false;
        }

        if (!AppDataAccess.TryReadBinding(meta, out var requestedBinding, out var bindingError))
        {
            error = bindingError;
            return false;
        }

        var queues = invocation.Manifest.Queues;
        for (var i = 0; i < queues.Count; i++)
        {
            if (string.Equals(queues[i].Name, queue, StringComparison.Ordinal))
            {
                if (requestedBinding is not null && !string.Equals(requestedBinding, queues[i].Database, StringComparison.Ordinal))
                {
                    error = HostFailure.Invalid("Requested database binding does not match the queue binding in the manifest.");
                    return false;
                }

                bindingName = queues[i].Database;
                maxAttempts = queues[i].MaxAttempts > 0 ? queues[i].MaxAttempts : null;
                error = null;
                return true;
            }
        }

        bindingName = requestedBinding;
        error = null;
        return true;
    }

    private static bool TryResolveTenant(AppInvocation invocation, out string tenant, out HostFailure? error)
    {
        if (invocation.Manifest.Tenancy is { Required: true })
        {
            if (invocation.Tenant is not { Id: { Length: > 0 } requiredId } || !AppQueueFormat.IsValidTenant(requiredId))
            {
                tenant = string.Empty;
                error = HostFailure.Forbidden("A tenant is required for this queue operation.");
                return false;
            }

            tenant = requiredId;
            error = null;
            return true;
        }

        if (invocation.Tenant is { Id: { Length: > 0 } tenantId } && AppQueueFormat.IsValidTenant(tenantId))
        {
            tenant = tenantId;
            error = null;
            return true;
        }

        if (invocation.SelectedTenant is { Length: > 0 } selected && AppQueueFormat.IsValidTenant(selected))
        {
            tenant = selected;
            error = null;
            return true;
        }

        tenant = string.Empty;
        error = null;
        return true;
    }

    private static JsonElement SerializeMessages(IReadOnlyList<AppQueueMessage> messages)
    {
        var array = new JsonArray();
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var obj = new JsonObject
            {
                ["id"] = m.Id,
                ["queue"] = m.Queue,
                ["payload"] = m.Payload.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(m.Payload.GetRawText()),
                ["attempt"] = m.Attempt,
                ["maxAttempts"] = m.MaxAttempts,
                ["enqueuedAt"] = m.EnqueuedAt.ToString("O", CultureInfo.InvariantCulture),
                ["expiresAt"] = m.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
                ["lease"] = m.Lease,
            };
            if (m.Key is not null)
            {
                obj["key"] = m.Key;
            }

            if (m.LastError is not null)
            {
                obj["lastError"] = m.LastError;
            }

            array.Add(obj);
        }

        return JsonSerializer.SerializeToElement(new JsonObject { ["messages"] = array });
    }

    private static bool TryReadIdAndLease(JsonElement meta, out string id, out string lease, out HostFailure? error)
    {
        id = ReadString(meta, "id") ?? string.Empty;
        lease = ReadString(meta, "lease") ?? string.Empty;
        if (id.Length == 0 || lease.Length == 0)
        {
            error = HostFailure.Invalid("id and lease are required.");
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryReadOptionalSeconds(JsonElement meta, string name, double min, double max, out double? value, out string error)
    {
        if (meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            value = null;
            error = string.Empty;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var parsed) || !double.IsFinite(parsed) || parsed < min || parsed > max)
        {
            value = null;
            error = $"{name} must be a number between {min} and {max}.";
            return false;
        }

        value = parsed;
        error = string.Empty;
        return true;
    }

    private static bool TryReadRequiredSeconds(JsonElement meta, string name, double min, double max, out double value, out string error)
    {
        if (!TryReadOptionalSeconds(meta, name, min, max, out var parsed, out error))
        {
            value = 0;
            return false;
        }

        if (parsed is null)
        {
            value = 0;
            error = $"{name} is required.";
            return false;
        }

        value = parsed.Value;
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
