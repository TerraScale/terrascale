using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed partial class FunctionHost
{
    public const int MaxQueueBodyBytes = 262_144;
    public const int MaxQueueDelayMs = 7 * 86_400_000;

    private async ValueTask<HostCallResult> SecretAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var name = Text(request, "name");
        if (!FunctionNames.IsSecret(name))
        {
            return HostAnswers.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        if (!context.Version.Secrets.Contains(name!, StringComparer.Ordinal))
        {
            return HostAnswers.Denied("secret", name!, $"The secret {name} is not listed in this version's manifest, so the function cannot read it.");
        }

        var outcome = await services.Secrets.ReadAsync(context.ProjectId, context.Environment.Name, name!, cancellationToken);
        switch (outcome)
        {
            case SecretValue secret:
                context.Remember(name!, secret.Value);
                return HostAnswers.Value("value", secret.Value);
            case StoreMissing:
                return HostAnswers.NotFound();
            case StoreFailed:
                return HostAnswers.Unavailable("Secrets could not be read right now.");
        }

        return HostAnswers.Unavailable("Secrets did not answer.");
    }

    private async ValueTask<HostCallResult> CallFunctionAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var target = Text(request, "function");
        var handler = Text(request, "handler");
        if (target is not null && handler is null && target.IndexOf('.', StringComparison.Ordinal) is var dot and > 0)
        {
            handler = target[(dot + 1)..];
            target = target[..dot];
        }

        if (!FunctionNames.IsFunction(target) || (handler is not null && !FunctionNames.IsHandler(handler)))
        {
            return HostAnswers.Invalid("functions.call needs a function name, optionally as name.handler.");
        }

        if (context.Grant("function", target!) is null)
        {
            return HostAnswers.Denied("function", target!, $"This function has no grant to call the function {target}. An Admin can add it in the function settings.");
        }

        if (context.CallDepth + 1 >= HostContext.MaxCallDepth)
        {
            return HostAnswers.Invalid($"Function calls can nest at most {HostContext.MaxCallDepth} deep.");
        }

        var args = request.TryGetProperty("args", out var value) ? value.Clone() : JsonElement.Parse("null");
        return await nested(new NestedCall(target!, handler, args), cancellationToken);
    }

    private static ValueTask<HostCallResult> RunAfterAsync(JsonElement request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(HostAnswers.Invalid("functions.runAfter needs background jobs, which this server does not run yet."));

    private async ValueTask<HostCallResult> EnqueueAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var address = Text(request, "queue");
        if (address?.Split('/') is not [var logical, var queue])
        {
            return HostAnswers.Invalid("queue.enqueue uses native queues as database/queue.");
        }

        if (!Identifiers.IsValidName(logical) || !QueueNames.IsValid(queue))
        {
            return HostAnswers.Invalid("queue.enqueue needs a database name and a queue name of 1-96 letters, digits, underscores, colons or hyphens.");
        }

        if (!context.CanWrite("queue", $"{logical}/{queue}"))
        {
            return HostAnswers.Denied("queue", $"{logical}/{queue}", $"This function has no write grant for the queue {logical}/{queue}. An Admin can add it in the function settings.");
        }

        if (!TryParseQueueSend(request, out var send, out var bodyBytes, out var error))
        {
            return HostAnswers.Invalid(error);
        }

        var resolved = await ResolveAsync(Database(logical), true, cancellationToken, granted: true);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (context.DryRun)
        {
            context.Discarded();
            return HostAnswers.Write(writer =>
            {
                writer.WriteString("kind", "ok");
                writer.WriteStartObject("value");
                writer.WriteString("id", Ulid.NewUlid(services.Time.GetUtcNow()).ToString());
                writer.WriteBoolean("duplicate", false);
                writer.WriteEndObject();
            });
        }

        var watch = Stopwatch.StartNew();
        var owner = await services.QueueAuthority.OwnerAfterHandoverAsync(db.Info, cancellationToken);
        if (owner is null)
        {
            return HostAnswers.Unavailable("The database queue owner is unavailable. Retry shortly.");
        }

        QueueReceipt? receipt = null;
        HostCallResult? refusal = null;
        if (string.Equals(owner, services.Server.Node, StringComparison.Ordinal))
        {
            using var scope = services.QueueAuthority.EnterScope(db.Info.ProjectId, db.Info.Id);
            var outcome = await services.Queues.ExecuteAsync(db.EngineKey, new SendQueueCommand(queue, [send]), 0, cancellationToken);
            (receipt, refusal) = MapSendOutcome(outcome);
        }
        else if (services.Discovery.Find(owner) is { } peer)
        {
            var payload = new FunctionQueueSendRequest(db.Info.ProjectId, db.Info.Name, queue, send);
            var reply = await services.PeerClient.SendAsync<FunctionQueueSendRequest, FunctionQueueSendResponse>(peer, FunctionQueuePeerEndpoint.SendPath, payload, cancellationToken);
            switch (reply)
            {
                case FunctionQueueSendResponse remote when remote.Id is not null:
                    receipt = new QueueReceipt(remote.Id, remote.Duplicate);
                    break;
                case FunctionQueueSendResponse remote:
                    receipt = null;
                    refusal = remote.Status == 400
                        ? HostAnswers.Invalid(remote.Error ?? "The queue rejected the message.")
                        : HostAnswers.Unavailable(remote.Error ?? "The database queue owner is unavailable. Retry shortly.");
                    break;
                case HistoryPeerMissing missing:
                    receipt = null;
                    refusal = HostAnswers.Unavailable($"The database queue owner could not be reached: {missing.Reason}.");
                    break;
            }
        }
        else
        {
            return HostAnswers.Unavailable("The database queue owner is unavailable. Retry shortly.");
        }

        if (receipt is null)
        {
            return refusal ?? HostAnswers.Unavailable("The queue did not answer.");
        }

        Meter(db.Name, EndpointGroups.Queues, watch, bodyBytes, 0, 0, receipt.Duplicate ? 0 : 1);
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "ok");
            writer.WriteStartObject("value");
            writer.WriteString("id", receipt.Id);
            writer.WriteBoolean("duplicate", receipt.Duplicate);
            writer.WriteEndObject();
        });
    }

    internal static (QueueReceipt? Receipt, HostCallResult? Refusal) MapSendOutcome(QueueOutcome outcome) => outcome switch
    {
        QueueSent sent when sent.Messages.Count > 0 => (sent.Messages[0], null),
        QueueFailure { Status: >= 500 } failure => (null, HostAnswers.Unavailable(failure.Message)),
        QueueFailure failure => (null, HostAnswers.Invalid(failure.Message)),
        StorageFailure storage => (null, HostAnswers.Engine(storage)),
        _ => (null, HostAnswers.Unavailable("The queue did not return a receipt.")),
    };

    internal static bool TryParseQueueSend(JsonElement request, out QueueSend send, out int bodyBytes, out string error)
    {
        send = null!;
        bodyBytes = 0;
        if (!request.TryGetProperty("payload", out var rawPayload) || rawPayload.ValueKind == JsonValueKind.Undefined)
        {
            error = "queue send needs a payload value.";
            return false;
        }

        var payload = rawPayload.Clone();
        bodyBytes = Encoding.UTF8.GetByteCount(payload.GetRawText());
        if (bodyBytes > MaxQueueBodyBytes)
        {
            error = "Message bodies cannot exceed 256 KiB.";
            return false;
        }

        int? delayMs = null;
        if (request.TryGetProperty("delayMs", out var rawDelay) && rawDelay.ValueKind != JsonValueKind.Null)
        {
            if (rawDelay.ValueKind != JsonValueKind.Number || !rawDelay.TryGetInt32(out var parsedDelay) || parsedDelay < 0 || parsedDelay > MaxQueueDelayMs)
            {
                error = "delayMs must be between 0 and 604800000 (7 days).";
                return false;
            }

            delayMs = parsedDelay;
        }

        DateTimeOffset? deliverAt = null;
        if (request.TryGetProperty("deliverAt", out var rawDeliverAt) && rawDeliverAt.ValueKind != JsonValueKind.Null)
        {
            if (rawDeliverAt.ValueKind != JsonValueKind.String || !rawDeliverAt.TryGetDateTimeOffset(out var parsedDeliverAt))
            {
                error = "deliverAt must be a valid timestamp.";
                return false;
            }

            deliverAt = parsedDeliverAt;
        }

        var dedup = Text(request, "deduplicationId") ?? Text(request, "key");
        if (dedup is not null && (dedup.Length is 0 or > 512 || dedup.Contains('\n', StringComparison.Ordinal) || dedup.Contains('\0', StringComparison.Ordinal)))
        {
            error = "deduplicationId must be 1 to 512 characters without newlines.";
            return false;
        }

        var group = Text(request, "group");
        if (group is not null && (group.Length is 0 or > 128 || group.Contains('\0', StringComparison.Ordinal)))
        {
            error = "group must be 1 to 128 characters.";
            return false;
        }

        send = new QueueSend(payload, delayMs, deliverAt, dedup, group);
        error = string.Empty;
        return true;
    }

    private static JsonElement Database(string logical) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["database"] = logical });
}
