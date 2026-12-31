using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Functions.Capacity;
using TerraScale.Functions.Hosting;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Functions.Api;
using TerraScale.Server.Features.Functions.Host;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed partial class FunctionQueueWorker(
    FunctionsSettings settings,
    FunctionsKillSwitch killSwitch,
    FunctionStore store,
    FunctionService functions,
    FunctionDeployments deployments,
    FunctionInvoker invoker,
    SystemStore system,
    FeatureGateStore features,
    BillingStore billing,
    QueueService queues,
    QueueAuthority authority,
    IFunctionAdmission admission,
    PeerDiscovery discovery,
    HistoryPeerClient peers,
    ServerConfig server,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<FunctionQueueWorker> logger) : BackgroundService
{
    private const int WaitMs = 5_000;
    private const int MaxBackoffMs = 300_000;
    private const int LeaseExtendSeconds = 45;
    private const int ReleaseDelayMs = 5_000;
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdlePause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SettlePatience = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettleRetryDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    private readonly Dictionary<string, Consumer> consumers = new(StringComparer.Ordinal);
    private DateTimeOffset nextReconcile = DateTimeOffset.MinValue;

    private sealed record Binding(
        string Id,
        string ProjectId,
        string OwnerId,
        string Function,
        string Environment,
        string Handler,
        string VersionId,
        string LogicalDatabase,
        string QueueName,
        string EngineKey,
        DatabaseInfo Database,
        int Concurrency,
        int BatchSize)
    {
        public string Fingerprint => $"{VersionId}|{Database.Id}|{QueueName}|{Concurrency}|{BatchSize}";
    }

    private sealed class Consumer(Binding binding, CancellationTokenSource stop)
    {
        public Binding Binding { get; } = binding;

        public CancellationTokenSource Stop { get; } = stop;

        public CancellationTokenSource Work { get; } = new();

        public Task[] Tasks { get; set; } = [];
    }

    internal static int BackoffMs(int attempt) =>
        (int)Math.Min(1000L << Math.Clamp(attempt - 1, 0, 20), MaxBackoffMs);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled)
        {
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        stoppingToken = stop.Token;
        using var timer = new PeriodicTimer(TickInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (killSwitch.IsActive())
                {
                    if (consumers.Count > 0)
                    {
                        await StopAllAsync(TimeSpan.Zero).ConfigureAwait(false);
                    }

                    continue;
                }

                if (time.GetUtcNow() < nextReconcile)
                {
                    continue;
                }

                nextReconcile = time.GetUtcNow() + ReconcileInterval;
                try
                {
                    await ReconcileAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    LogReconcileFault(logger, error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await StopAllAsync(StopGrace).ConfigureAwait(false);
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var wanted = new Dictionary<string, Binding>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        var allowed = new Dictionary<string, bool>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await store.ListPageAsync<DeploymentRecord>(FunctionStore.Deployments, 500, cursor, ct).ConfigureAwait(false);
            if (page is not StorePage<DeploymentRecord> list)
            {
                return;
            }

            foreach (var deployment in list.Items)
            {
                if (deployment.ActiveVersionId is null || deployment.TriggersPaused)
                {
                    continue;
                }

                if (!owners.TryGetValue(deployment.ProjectId, out var ownerId))
                {
                    ownerId = await system.GetProjectAsync(deployment.ProjectId, ct).ConfigureAwait(false) is ProjectInfo project ? project.OwnerId : null;
                    owners[deployment.ProjectId] = ownerId;
                }

                if (ownerId is null)
                {
                    continue;
                }

                if (!allowed.TryGetValue(ownerId, out var gateOn))
                {
                    gateOn = await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, ownerId, ct).ConfigureAwait(false) is PlatformFeatureEnabled;
                    allowed[ownerId] = gateOn;
                }

                if (!gateOn)
                {
                    continue;
                }

                if (await functions.FindAsync(deployment.ProjectId, deployment.Function, false, ct).ConfigureAwait(false) is not FunctionRecord fn)
                {
                    continue;
                }

                if (await functions.VersionAsync(fn, deployment.ActiveVersionId, ct).ConfigureAwait(false) is not VersionRecord { State: "ready" } version)
                {
                    continue;
                }

                var queueHandlers = version.Handlers.Where(h => h.Trigger == "queue" && !deployment.PausedTriggers.Contains(h.Name, StringComparer.Ordinal)).ToList();
                if (queueHandlers.Count == 0)
                {
                    continue;
                }

                if (await deployments.EnvironmentAsync(deployment.ProjectId, deployment.Environment, ct).ConfigureAwait(false) is not EnvironmentRecord env)
                {
                    continue;
                }

                foreach (var handler in queueHandlers)
                {
                    if (handler.Queue?.Split('/') is not [var logical, var queueName] || !Identifiers.IsValidName(logical) || !QueueNames.IsValid(queueName))
                    {
                        continue;
                    }

                    if (!fn.Grants.Any(grant => grant.Kind == "queue" && grant.Access == "write" && string.Equals(grant.Name, $"{logical}/{queueName}", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var dbName = env.Databases.TryGetValue(logical, out var mapped) ? mapped : logical;
                    if (PlatformIdentity.IsProtectedDatabase(deployment.ProjectId, dbName))
                    {
                        continue;
                    }

                    if (await system.GetDatabaseByNameAsync(deployment.ProjectId, dbName, ct).ConfigureAwait(false) is not DatabaseInfo { IsStrong: false, Tenant: null } db || !DatabaseReadiness.IsReady(db))
                    {
                        continue;
                    }

                    if (!DatabaseRegions.AllowsRegion(db.Regions, server.Region))
                    {
                        continue;
                    }

                    var id = $"{deployment.ProjectId}/{deployment.Function}/{deployment.Environment}/{handler.Name}";
                    var concurrency = Math.Clamp(handler.Concurrency ?? 1, 1, 16);
                    var batchSize = Math.Clamp(handler.BatchSize ?? 1, 1, 25);
                    wanted[id] = new Binding(
                        id,
                        deployment.ProjectId,
                        ownerId,
                        deployment.Function,
                        deployment.Environment,
                        handler.Name,
                        version.Id,
                        logical,
                        queueName,
                        SystemStore.ResolveEngineKey(deployment.ProjectId, db.Name),
                        db,
                        concurrency,
                        batchSize);
                }
            }

            cursor = list.NextCursor;
        }
        while (cursor is not null);

        foreach (var (id, existing) in consumers.ToArray())
        {
            if (!wanted.TryGetValue(id, out var next) || existing.Binding.Fingerprint != next.Fingerprint)
            {
                _ = consumers.Remove(id);
                await StopConsumerAsync(existing, TimeSpan.Zero).ConfigureAwait(false);
            }
        }

        foreach (var (id, binding) in wanted)
        {
            if (!consumers.ContainsKey(id))
            {
                var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var consumer = new Consumer(binding, stop);
                consumer.Tasks = [.. Enumerable.Range(0, binding.Concurrency).Select(_ => Task.Run(() => LoopAsync(consumer, stop.Token), CancellationToken.None))];
                consumers[id] = consumer;
            }
        }
    }

    private async Task LoopAsync(Consumer consumer, CancellationToken ct)
    {
        var binding = consumer.Binding;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (killSwitch.IsActive())
                {
                    await Task.Delay(TickInterval, time, ct).ConfigureAwait(false);
                    continue;
                }

                if (!await authority.IsLocalAsync(binding.Database, ct).ConfigureAwait(false))
                {
                    await Task.Delay(ReconcileInterval, time, ct).ConfigureAwait(false);
                    continue;
                }

                bool dueNow;
                using (authority.EnterScope(binding.Database.ProjectId, binding.Database.Id))
                {
                    dueNow = await queues.WaitForDueAsync(binding.EngineKey, binding.QueueName, WaitMs, ct).ConfigureAwait(false);
                }

                if (!dueNow)
                {
                    continue;
                }

                await ProcessOneBatchAsync(binding, ct, consumer.Work.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                LogWorkerFault(logger, binding.Function, binding.QueueName, error.GetType().Name);
                try
                {
                    await Task.Delay(IdlePause, time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task ProcessOneBatchAsync(Binding binding, CancellationToken ct, CancellationToken work)
    {
        if (killSwitch.IsActive())
        {
            return;
        }

        if (await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, binding.OwnerId, ct).ConfigureAwait(false) is not PlatformFeatureEnabled)
        {
            await Task.Delay(ReconcileInterval, time, ct).ConfigureAwait(false);
            return;
        }

        var quota = await billing.CheckMonthlyRequestQuotaAsync(binding.OwnerId, binding.ProjectId, ct).ConfigureAwait(false);
        if (quota is not QuotaAvailable available)
        {
            await Task.Delay(IdlePause, time, ct).ConfigureAwait(false);
            return;
        }

        if (services.GetService<FunctionsSupervisor>() is { } supervisor
            && await supervisor.WaitReadyAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false))
        {
            services.GetService<CapacityController>()?.RefreshNow();
        }

        var plan = available.PlanSlug;
        var budget = FunctionBudgets.Interactive(plan);
        var admitted = await admission.AdmitAsync(
            new AdmissionRequest(Ulid.NewUlid(time.GetUtcNow()).ToString(), binding.ProjectId, FunctionPlans.FromSlug(plan), AdmissionLane.Background, budget.MemoryBytes, time.GetUtcNow()),
            ct).ConfigureAwait(false);
        if (admitted is not AdmissionTicket ticket)
        {
            var wait = admitted switch
            {
                AdmissionDeferred deferred => deferred.RetryAfter,
                AdmissionBusy busy => busy.RetryAfter,
                AdmissionUnavailable unavailable => unavailable.RetryAfter,
                AdmissionTicket => TickInterval,
            };
            await Task.Delay(ClampDelay(wait), time, ct).ConfigureAwait(false);
            return;
        }

        using (ticket)
        {
            if (killSwitch.IsActive()
                || await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, binding.OwnerId, ct).ConfigureAwait(false) is not PlatformFeatureEnabled
                || !await authority.IsLocalAsync(binding.Database, ct).ConfigureAwait(false))
            {
                return;
            }

            QueueReceived? received;
            using (authority.EnterScope(binding.Database.ProjectId, binding.Database.Id))
            {
                received = await queues.ExecuteAsync(binding.EngineKey, new ReceiveQueueCommand(binding.QueueName, binding.BatchSize, LeaseExtendSeconds), 0, ct).ConfigureAwait(false) switch
                {
                    QueueReceived messages => messages,
                    QueueList or QueueStats or QueueSent or QueueMessageInfo or QueueMessagesPage or QueueMutation or QueueReplayed or QueuePurged or QueueDeleted or TopicPublished or QueueTopics or QueueReleased or QueueFailure or StorageFailure => null,
                };
            }

            if (received is null || received.Messages.Count == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), time, ct).ConfigureAwait(false);
                return;
            }

            if (ct.IsCancellationRequested
                || killSwitch.IsActive()
                || await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, binding.OwnerId, work).ConfigureAwait(false) is not PlatformFeatureEnabled)
            {
                await ReleaseWithoutAttemptAsync(binding, received.Messages).ConfigureAwait(false);
                return;
            }

            var items = received.Messages.Select(static msg => new QueueBatchItem(
                msg.Id,
                msg.RawBodyUtf8 is { Length: > 0 } raw ? raw : JsonSerializer.SerializeToUtf8Bytes(msg.Body, ServerJson.Options),
                msg.Attempt,
                msg.EnqueuedAt,
                msg.Group)).ToList();
            var first = items[0];
            var queueAddress = $"{binding.LogicalDatabase}/{binding.QueueName}";
            var queueEvent = new QueueEvent(queueAddress, first.MessageId, first.PayloadJson, first.Attempt, first.EnqueuedAt, items);
            var eventJson = JsonSerializer.SerializeToElement(new { queue = queueAddress, count = items.Count, messageIds = items.Select(static item => item.MessageId).ToArray() }, ServerJson.Options);

            using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(work);
            var renewTask = ExtendWhileRunningAsync(binding, received.Messages, leaseCts.Token);
            InvokeOutcome outcome;
            try
            {
                outcome = await invoker.InvokeAsync(
                    new InvokeRequest(
                        binding.ProjectId,
                        binding.OwnerId,
                        binding.Function,
                        binding.Handler,
                        binding.Environment,
                        "queue",
                        queueEvent,
                        eventJson,
                        false,
                        null,
                        0,
                        "queue:" + queueAddress,
                        Lane: AdmissionLane.Background,
                        Ticket: ticket),
                    work).ConfigureAwait(false);
            }
            finally
            {
                await leaseCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await renewTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            await SettleBatchAsync(binding, received.Messages, outcome).ConfigureAwait(false);
        }
    }

    private async Task ExtendWhileRunningAsync(Binding binding, IReadOnlyList<QueueDelivery> messages, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), time, ct).ConfigureAwait(false);
            if (!await authority.IsLocalAsync(binding.Database, ct).ConfigureAwait(false))
            {
                return;
            }

            using (authority.EnterScope(binding.Database.ProjectId, binding.Database.Id))
            {
                foreach (var msg in messages)
                {
                    _ = await queues.ExecuteAsync(binding.EngineKey, new SettleQueueCommand(binding.QueueName, msg.Id, msg.Lease, "extend", VisibilitySeconds: LeaseExtendSeconds), 0, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task SettleBatchAsync(Binding binding, IReadOnlyList<QueueDelivery> messages, InvokeOutcome outcome)
    {
        if (outcome is InvokeCompleted { Detail.Status: "ok" })
        {
            await SettleAsync(binding, messages, static msg => new SettleQueueCommand(string.Empty, msg.Id, msg.Lease, "ack")).ConfigureAwait(false);
            return;
        }

        var transientStop = outcome switch
        {
            FunctionProblem { Code: "functions_unavailable" or "functions_busy" or "quota_unavailable" } => true,
            InvokeCompleted { Detail.Error.Type: "Cancelled" } => true,
            _ => false,
        };
        if (transientStop)
        {
            await ReleaseWithoutAttemptAsync(binding, messages).ConfigureAwait(false);
            return;
        }

        var errorText = outcome switch
        {
            InvokeCompleted done => done.Detail.Error?.Message ?? "Function handler failed.",
            FunctionProblem problem => problem.Message,
        };
        if (errorText.Length > 1000)
        {
            errorText = errorText[..1000];
        }

        await SettleAsync(binding, messages, msg => new SettleQueueCommand(string.Empty, msg.Id, msg.Lease, "retry", DelayMs: BackoffMs(msg.Attempt), Error: errorText)).ConfigureAwait(false);
    }

    private Task ReleaseWithoutAttemptAsync(Binding binding, IReadOnlyList<QueueDelivery> messages) =>
        SettleAsync(binding, messages, static msg => new SettleQueueCommand(string.Empty, msg.Id, msg.Lease, "retry", DelayMs: ReleaseDelayMs) { KeepAttempt = true });

    private async Task SettleAsync(Binding binding, IReadOnlyList<QueueDelivery> messages, Func<QueueDelivery, SettleQueueCommand> command)
    {
        var started = time.GetTimestamp();
        var open = messages.Select(msg => command(msg) with { Queue = binding.QueueName }).ToList();
        while (true)
        {
            var left = new List<SettleQueueCommand>();
            foreach (var settle in open)
            {
                if (!await TrySettleAsync(binding, settle).ConfigureAwait(false))
                {
                    left.Add(settle);
                }
            }

            if (left.Count == 0)
            {
                return;
            }

            if (time.GetElapsedTime(started) >= SettlePatience)
            {
                LogNotSettled(logger, left.Count, binding.QueueName, binding.Function);
                return;
            }

            open = left;
            await Task.Delay(SettleRetryDelay, time, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> TrySettleAsync(Binding binding, SettleQueueCommand settle)
    {
        var owner = await authority.OwnerAsync(binding.Database, CancellationToken.None).ConfigureAwait(false);
        if (string.Equals(owner, server.Node, StringComparison.Ordinal))
        {
            using (authority.EnterScope(binding.Database.ProjectId, binding.Database.Id))
            {
                return FunctionQueueSettlePeerEndpoint.IsFinal(await queues.ExecuteAsync(binding.EngineKey, settle, 0, CancellationToken.None).ConfigureAwait(false));
            }
        }

        if (owner is null || discovery.Find(owner) is not { } peer)
        {
            return false;
        }

        var request = new FunctionQueueSettleRequest(binding.ProjectId, binding.Database.Name, settle.Queue, settle.Id, settle.Lease, settle.Action, settle.DelayMs, settle.Error, settle.KeepAttempt);
        return await peers.SendAsync<FunctionQueueSettleRequest, FunctionQueueSettleResponse>(peer, FunctionQueuePeerEndpoint.SettlePath, request, CancellationToken.None).ConfigureAwait(false)
            is FunctionQueueSettleResponse { Settled: true };
    }

    private static TimeSpan ClampDelay(TimeSpan value) =>
        value < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : value > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : value;

    private async Task StopConsumerAsync(Consumer consumer, TimeSpan grace)
    {
        await consumer.Stop.CancelAsync().ConfigureAwait(false);
        var running = Task.WhenAll(consumer.Tasks);
        if (grace > TimeSpan.Zero)
        {
            await Task.WhenAny(running, Task.Delay(grace, time, CancellationToken.None)).ConfigureAwait(false);
        }

        await consumer.Work.CancelAsync().ConfigureAwait(false);
        try
        {
            await running.WaitAsync(SettlePatience + TickInterval, time).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
        }

        consumer.Stop.Dispose();
        consumer.Work.Dispose();
    }

    private async Task StopAllAsync(TimeSpan grace)
    {
        var active = consumers.Values.ToArray();
        consumers.Clear();
        await Task.WhenAll(active.Select(consumer => StopConsumerAsync(consumer, grace))).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 9421, Level = LogLevel.Warning, Message = "Function queue trigger reconcile failed with {Fault}")]
    private static partial void LogReconcileFault(ILogger logger, string fault);

    [LoggerMessage(EventId = 9422, Level = LogLevel.Warning, Message = "Function queue trigger {Function} on {Queue} failed with {Fault}")]
    private static partial void LogWorkerFault(ILogger logger, string function, string queue, string fault);

    [LoggerMessage(EventId = 9423, Level = LogLevel.Warning, Message = "{Count} messages of queue {Queue} were handled by function {Function} but the queue could not take the result, so they can run again")]
    private static partial void LogNotSettled(ILogger logger, int count, string queue, string function);
}
