using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed record AppQueueCall(string Op, string Queue, string? Tenant, JsonElement? Payload = null,
    string? Id = null, string? Lease = null, int? DelayMs = null, int? Visibility = null, int Limit = 1,
    string? Key = null, int? Attempts = null, string? Error = null, string? Traceparent = null);

public sealed record AppQueueReply(HostFailure? Failure = null, string? Id = null, bool Duplicate = false,
    DateTimeOffset? Due = null, IReadOnlyList<AppQueueMessage>? Messages = null, int Attempt = 0,
    string? Reason = null, bool Lost = false, string? Bookmark = null)
{
    public static AppQueueReply Unavailable() => new(HostFailure.Unavailable("The database queue owner is unavailable. Retry shortly."));
}

public sealed class AppNativeQueues(AppDataAccess access, QueueService queues, QueueAuthority authority,
    FleetKeyAccess fleet, AppQueuePeer peer, ReplicationCoordinator replication, TimeProvider time)
{
    private static int Seconds(TimeSpan value) => (int)Math.Ceiling(value.TotalSeconds);

    public async ValueTask<AppQueueSendOutcome> SendAsync(AppInvocation invocation, string? binding, string queue,
        JsonElement payload, TimeSpan delay, string? key, string tenant, int? attempts, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("send", queue, tenant, payload,
            DelayMs: (int)AppQueueFormat.CeilMilliseconds(delay), Key: key, Attempts: attempts,
            Traceparent: AppTraceRecorder.OutboundTraceparent(invocation)), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        if (result.Duplicate) { return new AppQueueDuplicate(result.Id!, key!, null, 0); }
        return new AppQueueEnqueued(result.Id!, key, result.Due!.Value);
    }

    public async ValueTask<AppQueueReceiveOutcome> ReceiveAsync(AppInvocation invocation, string? binding, string queue,
        int limit, TimeSpan? lease, string? tenant, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("receive", queue, tenant,
            Visibility: lease is { } duration ? Seconds(duration) : null, Limit: limit), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        return new AppQueueBatch(result.Messages!, result.Due);
    }

    public async ValueTask<AppQueueAckOutcome> AckAsync(AppInvocation invocation, string? binding, string queue,
        string id, string lease, string tenant, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("ack", queue, tenant, Id: id, Lease: lease), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        if (result.Lost) { return new AppQueueLeaseLost(id); }
        return new AppQueueAcked(id, false);
    }

    public async ValueTask<AppQueueRetryOutcome> RetryAsync(AppInvocation invocation, string? binding, string queue,
        string id, string lease, TimeSpan? delay, string? error, string tenant, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("retry", queue, tenant, Id: id, Lease: lease,
            DelayMs: delay is { } wait ? (int)AppQueueFormat.CeilMilliseconds(wait) : null, Error: error), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        if (result.Lost) { return new AppQueueLeaseLost(id); }
        if (result.Reason is { } reason) { return new AppQueueDeadLettered(id, reason, result.Attempt); }
        return new AppQueueRetryScheduled(id, result.Attempt, result.Due!.Value);
    }

    public async ValueTask<AppQueueDeadLetterOutcome> DeadLetterAsync(AppInvocation invocation, string? binding, string queue,
        string id, string lease, string? reason, string tenant, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("deadLetter", queue, tenant, Id: id,
            Lease: lease, Error: reason), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        if (result.Lost) { return new AppQueueLeaseLost(id); }
        return new AppQueueDeadLettered(id, result.Reason!, result.Attempt);
    }

    public async ValueTask<AppQueueExtendOutcome> ExtendLeaseAsync(AppInvocation invocation, string? binding, string queue,
        string id, string lease, TimeSpan duration, string tenant, long bytesIn, CancellationToken ct)
    {
        var result = await ExecuteAsync(invocation, binding, new AppQueueCall("extend", queue, tenant, Id: id,
            Lease: lease, Visibility: Seconds(duration)), bytesIn, ct).ConfigureAwait(false);
        if (result.Failure is { } failure) { return failure; }
        if (result.Lost) { return new AppQueueLeaseLost(id); }
        return new AppQueueExtended(id, lease, result.Due!.Value, default);
    }

    private async ValueTask<AppQueueReply> ExecuteAsync(AppInvocation invocation, string? binding, AppQueueCall call, long bytesIn, CancellationToken ct)
    {
        if (fleet.Level < KeyAccessLevels.QueueLabels) { return AppQueueReply.Unavailable(); }
        var batch = call.Op == "receive";
        AppQueueReply? reply = null;
        var result = await access.ExecuteWriteAsync(invocation, new AppDataWriteOptions(binding, EndpointGroups.Queues, bytesIn, IsBatch: batch),
            async (ctx, token) =>
            {
                if (batch && !ctx.Batch.TryReserve(call.Limit)) { return AppDataWriteResult.Failed(ctx.Batch.ExceededFailure()); }
                var db = ctx.Target.Database;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
                try
                {
                    if (await authority.IsLocalAsync(db, linked.Token).ConfigureAwait(false))
                    {
                        reply = await LocalAsync(ctx.Target, call, linked.Token).ConfigureAwait(false);
                    }
                    else if (call.Tenant is null)
                    {
                        reply = new AppQueueReply(Messages: []);
                    }
                    else
                    {
                        reply = await peer.ForwardAsync(invocation, ctx.Target, call, linked.Token).ConfigureAwait(false);
                        if (Engine.Replication.CausalBookmark.TryParse(reply.Bookmark, out var bookmark))
                        {
                            replication.CurrentCommitScope?.Record(ctx.Target.EngineKey, bookmark);
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    reply = AppQueueReply.Unavailable();
                }
                if (reply.Failure is { } error) { return AppDataWriteResult.Failed(error); }
                var writes = reply.Messages?.Count ?? (reply.Lost || reply.Duplicate ? 0 : 1);
                if (batch) { ctx.Batch.Commit(writes); }
                return AppDataWriteResult.Ok(AppDataAccess.NullJsonElement(), writes, 0, operations: writes);
            }, ct).ConfigureAwait(false);
        return result is HostFailure failure ? new AppQueueReply(failure) : reply ?? AppQueueReply.Unavailable();
    }

    internal async ValueTask<AppQueueReply> LocalAsync(AppDataTarget target, AppQueueCall call, CancellationToken ct)
    {
        using var scope = authority.EnterScope(target.Database.ProjectId, target.Database.Id);
        QueueCommand command = call.Op switch
        {
            "send" => new SendQueueCommand(call.Queue, [new QueueSend(call.Payload ?? AppDataAccess.NullJsonElement(),
                DelayMs: call.DelayMs, DeduplicationId: call.Key)
            {
                Tenant = string.IsNullOrEmpty(call.Tenant) ? null : call.Tenant,
                AttemptLimit = call.Attempts,
                Traceparent = call.Traceparent,
                KeepKey = call.Key is not null,
            }]),
            "receive" => new ReceiveQueueCommand(call.Queue, call.Limit, call.Visibility) { Tenant = call.Tenant },
            _ => new SettleQueueCommand(call.Queue, call.Id!, call.Lease!, call.Op, call.DelayMs, call.Visibility,
                call.Op == "retry" ? call.Error : null) { Tenant = call.Tenant, Reason = call.Error },
        };
        var outcome = await queues.ExecuteAsync(target.EngineKey, command, 0, ct).ConfigureAwait(false);
        return outcome switch
        {
            QueueSent { Messages: [var receipt] } => new AppQueueReply(Id: receipt.Id, Duplicate: receipt.Duplicate, Due: receipt.VisibleAt),
            QueueReceived received => new AppQueueReply(Due: received.NextDueAt, Messages: received.Messages.Select(m =>
                new AppQueueMessage(m.Id, m.Tenant ?? string.Empty, call.Queue, m.Key, m.Body, m.Attempt, m.MaxAttempts,
                    m.EnqueuedAt, m.ExpiresAt, m.Lease, default, m.LastError, m.Traceparent)).ToArray()),
            QueueMutation mutation => new AppQueueReply(Id: mutation.Id, Due: mutation.DueAt ?? mutation.ExpiresAt,
                Attempt: mutation.Attempt, Reason: mutation.DeadReason),
            QueueFailure { Code: "lease_lost" } => new AppQueueReply(Lost: true),
            QueueFailure { Status: 400 } invalid => new AppQueueReply(HostFailure.Invalid(invalid.Message)),
            _ => AppQueueReply.Unavailable(),
        };
    }
}
