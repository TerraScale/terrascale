using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppQueueWorker(
    AppCatalog catalog,
    AppService apps,
    AppDocumentStore documents,
    SystemStore store,
    QueueService queues,
    QueueAuthority authority,
    TimeProvider time,
    ILogger<AppQueueWorker> logger) : BackgroundService
{
    private const int WaitMs = 20_000;
    private const int MaxBackoffMs = 300_000;
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim slots = new(2, 2);
    private readonly Dictionary<string, Consumer> consumers = new(StringComparer.Ordinal);

    internal sealed record Binding(AppKey App, string DatabaseName, string DatabaseId, string Queue)
    {
        public string Id => $"{App.Id}/{DatabaseId}/{Queue}";
    }

    private sealed class Consumer(Binding binding, string engineKey, DatabaseInfo database, CancellationTokenSource stop)
    {
        public Binding Binding { get; } = binding;
        public string EngineKey { get; } = engineKey;
        public DatabaseInfo Database { get; set; } = database;
        public CancellationTokenSource Stop { get; } = stop;
        public Task Running { get; set; } = Task.CompletedTask;
    }

    private sealed record Target(string EngineKey, DatabaseInfo Database);
    private sealed record Unbound;
    private sealed record Unavailable;
    private readonly union Resolution(Target, Unbound, Unavailable);

    internal static IEnumerable<Binding> Bindings(AppRecord record) =>
        record.Releases[0] is { Database: { ReadOnly: false } database, Queues: { } bound }
            ? bound.Where(AppQueues.IsName).Select(queue => new Binding(record.Key, database.Name, database.Id, queue))
            : [];

    internal static int Backoff(int attempt) =>
        (int)Math.Min(1000L << Math.Clamp(attempt - 1, 0, 20), MaxBackoffMs);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    LogReconcileFaulted(logger, ex);
                }
                await Task.Delay(Refresh, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await StopAllAsync();
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var wanted = new Dictionary<string, Binding>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await catalog.ListAllAsync(cursor, ct) switch
            {
                AppRecordPage items => items,
                HostingError => null,
            };
            if (page is null)
            {
                LogCatalogUnavailable(logger);
                return;
            }
            foreach (var binding in page.Items.SelectMany(Bindings))
            {
                wanted[binding.Id] = binding;
            }
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        var targets = new Dictionary<(string ProjectId, string Name, string Id), Resolution>();
        foreach (var binding in wanted.Values.ToArray())
        {
            var location = (binding.App.ProjectId, binding.DatabaseName, binding.DatabaseId);
            if (!targets.TryGetValue(location, out var resolution))
            {
                resolution = await ResolveAsync(binding, ct);
                targets[location] = resolution;
            }
            var running = consumers.GetValueOrDefault(binding.Id);
            var active = running is { Running.IsCompleted: false };
            var keep = resolution switch
            {
                Target ready => Apply(binding, active ? running : null, ready, ct),
                Unbound => false,
                Unavailable => active,
            };
            if (!keep)
            {
                wanted.Remove(binding.Id);
            }
        }

        foreach (var id in consumers.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
        {
            var consumer = consumers[id];
            consumers.Remove(id);
            await StopAsync(consumer);
        }
    }

    private async ValueTask<Resolution> ResolveAsync(Binding binding, CancellationToken ct) =>
        await documents.ResolveAsync(binding.App, binding.DatabaseName, ct) switch
        {
            AppDatabaseLocation location when location.Id == binding.DatabaseId =>
                await store.GetDatabaseByNameAsync(binding.App.ProjectId, binding.DatabaseName, ct) switch
                {
                    DatabaseInfo database when database.Id == binding.DatabaseId && database.ProjectId == binding.App.ProjectId =>
                        new Target(location.EngineKey, database),
                    DatabaseInfo or SystemNotFound => new Unbound(),
                    SystemStorageError => new Unavailable(),
                },
            AppDatabaseLocation => new Unbound(),
            HostingError { Status: >= 500 } => new Unavailable(),
            HostingError => new Unbound(),
        };

    private bool Apply(Binding binding, Consumer? running, Target target, CancellationToken ct)
    {
        if (running is not null)
        {
            running.Database = target.Database;
            return true;
        }
        Start(binding, target, ct);
        return true;
    }

    private void Start(Binding binding, Target target, CancellationToken ct)
    {
        if (consumers.Remove(binding.Id, out var finished))
        {
            finished.Stop.Dispose();
        }
        var consumer = new Consumer(binding, target.EngineKey, target.Database, CancellationTokenSource.CreateLinkedTokenSource(ct));
        consumers[binding.Id] = consumer;
        consumer.Running = Task.Run(() => ConsumeAsync(consumer, consumer.Stop.Token), CancellationToken.None);
    }

    private async Task ConsumeAsync(Consumer consumer, CancellationToken ct)
    {
        var binding = consumer.Binding;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await authority.IsLocalAsync(consumer.Database, ct))
                {
                    await Task.Delay(Refresh, time, ct);
                    continue;
                }
                QueueReceived? received;
                using (authority.EnterScope(consumer.Database.ProjectId, consumer.Database.Id))
                {
                    received = await queues.ExecuteAsync(consumer.EngineKey, new ReceiveQueueCommand(binding.Queue) { WaitOnly = true }, WaitMs, ct) switch
                    {
                        QueueReceived messages => messages,
                        QueueList or QueueStats or QueueSent or QueueMessageInfo or QueueMessagesPage or QueueMutation or QueueReplayed or QueuePurged or QueueDeleted or QueueFailure or StorageFailure => null,
                    };
                }
                if (received is null)
                {
                    LogReceiveFailed(logger, binding.App.Id, binding.Queue);
                    await Task.Delay(Pause, time, ct);
                    continue;
                }
                if (received.NextDueAt is { } due && due <= time.GetUtcNow() && !await DeliverAsync(consumer, ct))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogConsumerFaulted(logger, ex, binding.App.Id, binding.Queue);
                try
                {
                    await Task.Delay(Pause, time, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> DeliverAsync(Consumer consumer, CancellationToken ct)
    {
        var binding = consumer.Binding;
        QueueDelivery? delivery = null;
        var failed = false;
        async ValueTask<AppQueueMessage?> ClaimAsync(CancellationToken token)
        {
            QueueReceived? received;
            using (authority.EnterScope(consumer.Database.ProjectId, consumer.Database.Id))
            {
                received = await queues.ExecuteAsync(consumer.EngineKey, new ReceiveQueueCommand(binding.Queue), 0, token) switch
                {
                    QueueReceived messages => messages,
                    QueueList or QueueStats or QueueSent or QueueMessageInfo or QueueMessagesPage or QueueMutation or QueueReplayed or QueuePurged or QueueDeleted or QueueFailure or StorageFailure => null,
                };
            }
            if (received is null)
            {
                failed = true;
                return null;
            }
            delivery = received.Messages.Count == 0 ? null : received.Messages[0];
            return delivery is null ? null : new AppQueueMessage(
                binding.Queue, delivery.Id, delivery.Body, delivery.Group, delivery.Attempt, delivery.EnqueuedAt);
        }

        HostingError? error;
        await slots.WaitAsync(ct);
        try
        {
            if (!await authority.IsLocalAsync(consumer.Database, ct)) { return true; }
            var database = new AppDatabase(binding.DatabaseName, binding.DatabaseId, false);
            error = await apps.DeliverAsync(binding.App, database, binding.Queue, ClaimAsync, ct) switch
            {
                HostingSuccess => null,
                HostingError rejected => rejected,
            };
        }
        finally
        {
            slots.Release();
        }

        if (delivery is null)
        {
            if (error is { Code: "queue_binding_changed" or "app_not_found" }) { return false; }
            if (failed || error is not null)
            {
                LogReceiveFailed(logger, binding.App.Id, binding.Queue);
                await Task.Delay(Pause, time, ct);
            }
            return true;
        }
        if (!await authority.IsLocalAsync(consumer.Database, CancellationToken.None))
        {
            return true;
        }
        var settle = error is null
            ? new SettleQueueCommand(binding.Queue, delivery.Id, delivery.Lease, "ack")
            : Retry(binding, delivery, error);
        string? failure;
        using (authority.EnterScope(consumer.Database.ProjectId, consumer.Database.Id))
        {
            failure = await queues.ExecuteAsync(consumer.EngineKey, settle, 0, CancellationToken.None) switch
            {
                QueueFailure rejected => rejected.Code,
                StorageFailure => "storage_unavailable",
                QueueMutation or QueueList or QueueStats or QueueSent or QueueReceived or QueueMessageInfo or QueueMessagesPage or QueueReplayed or QueuePurged or QueueDeleted => null,
            };
        }
        if (failure is not null)
        {
            LogSettleFailed(logger, binding.App.Id, binding.Queue, settle.Action, failure);
        }
        return true;
    }

    private SettleQueueCommand Retry(Binding binding, QueueDelivery delivery, HostingError error)
    {
        LogDeliveryFailed(logger, binding.App.Id, binding.Queue, delivery.Attempt, error.Code);
        return new SettleQueueCommand(binding.Queue, delivery.Id, delivery.Lease, "retry", DelayMs: Backoff(delivery.Attempt));
    }

    private static async Task StopAsync(Consumer consumer)
    {
        await consumer.Stop.CancelAsync();
        try
        {
            await consumer.Running;
        }
        catch (OperationCanceledException)
        {
        }
        consumer.Stop.Dispose();
    }

    private async Task StopAllAsync()
    {
        var running = consumers.Values.ToArray();
        consumers.Clear();
        await Task.WhenAll(running.Select(StopAsync));
    }

    public override void Dispose()
    {
        slots.Dispose();
        base.Dispose();
    }

    [LoggerMessage(EventId = 9101, Level = LogLevel.Error, Message = "Refreshing app queue workers failed; the next refresh retries")]
    private static partial void LogReconcileFaulted(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 9102, Level = LogLevel.Warning, Message = "App catalog is unavailable; queue workers keep their current bindings")]
    private static partial void LogCatalogUnavailable(ILogger logger);

    [LoggerMessage(EventId = 9103, Level = LogLevel.Warning, Message = "App {App} could not receive from queue {Queue}")]
    private static partial void LogReceiveFailed(ILogger logger, string app, string queue);

    [LoggerMessage(EventId = 9104, Level = LogLevel.Error, Message = "App {App} worker for queue {Queue} failed unexpectedly")]
    private static partial void LogConsumerFaulted(ILogger logger, Exception exception, string app, string queue);

    [LoggerMessage(EventId = 9105, Level = LogLevel.Information, Message = "App {App} did not handle a message from queue {Queue} on attempt {Attempt}: {Code}")]
    private static partial void LogDeliveryFailed(ILogger logger, string app, string queue, int attempt, string code);

    [LoggerMessage(EventId = 9106, Level = LogLevel.Warning, Message = "App {App} could not {Action} a message from queue {Queue}: {Code}")]
    private static partial void LogSettleFailed(ILogger logger, string app, string queue, string action, string code);
}
