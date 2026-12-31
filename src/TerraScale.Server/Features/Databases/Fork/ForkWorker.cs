using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal sealed record ForkJob(DatabaseInfo Source, DatabaseInfo Destination, bool Copy, StorageReservation Reservation);

public sealed partial class ForkWorker(SystemStore store, DocumentEngine engine, TimeProvider time, ReplicationCoordinator coordinator, ILogger<ForkWorker> logger) : BackgroundService
{
    [LoggerMessage(EventId = 8431, Level = LogLevel.Warning, Message = "Database copy stopped with {Failure}")]
    private static partial void CopyStopped(ILogger logger, string failure);

    [LoggerMessage(EventId = 8432, Level = LogLevel.Warning, Message = "Fork cleanup failed with {Failure}")]
    private static partial void CleanupFailed(ILogger logger, string failure);

    private readonly ConcurrentDictionary<string, byte> active = new(StringComparer.Ordinal);
    private readonly Channel<ForkJob> jobs = Channel.CreateBounded<ForkJob>(2);

    private readonly SemaphoreSlim slots = new(2, 2);

    internal sealed class Admission(SemaphoreSlim slots) : IDisposable
    {
        private bool transferred;

        internal void Transfer() => transferred = true;

        public void Dispose()
        {
            if (!transferred)
            {
                slots.Release();
                transferred = true;
            }
        }
    }

    internal async ValueTask<Admission> WaitForPreviewAsync(CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        return new Admission(slots);
    }

    internal bool Schedule(ForkJob job, Admission? admission)
    {
        if (admission is null && !slots.Wait(0))
        {
            return false;
        }

        admission?.Transfer();
        if (active.TryAdd(job.Destination.Id, 0))
        {
            if (jobs.Writer.TryWrite(job))
            {
                return true;
            }
            active.TryRemove(job.Destination.Id, out _);
        }

        slots.Release();
        return false;
    }

    public override void Dispose()
    {
        base.Dispose();
        slots.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ConsumeAsync(stoppingToken), ConsumeAsync(stoppingToken), SweepAsync(stoppingToken));

    private async Task SweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await store.SweepForksAsync(coordinator, active.ContainsKey, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                CleanupFailed(logger, ex.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(15), time, ct);
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        await foreach (var job in jobs.Reader.ReadAllAsync(ct))
        {
            try
            {
                await RunJobAsync(job, ct);
            }
            finally
            {
                active.TryRemove(job.Destination.Id, out _);
                slots.Release();
            }
        }
    }

    private async Task RunJobAsync(ForkJob job, CancellationToken ct)
    {
        using var reservation = job.Reservation;
        var db = job.Destination;
        try
        {
            var remaining = db.Fork!.StartedAt + SystemStore.ForkLifetime - time.GetUtcNow();
            using var timeout = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            if (await CopyAsync(job, stop))
            {
                return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            CopyStopped(logger, ex.GetType().Name);
        }

        await store.ChangeForkAsync(db, db.Fork! with { State = "failed", Error = "Could not finish the copy. Start a new copy." }, 0, ct);
    }

    private async Task<bool> CopyAsync(ForkJob job, CancellationTokenSource stop)
    {
        var db = job.Destination;
        var ct = stop.Token;
        var progress = db.Fork!;
        if (!await store.ChangeForkAsync(db, progress, 0, ct))
        {
            return false;
        }

        long copied = 0;
        using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewAsync(heartbeat.Token);
        GateLease? lifecycle = null;
        try
        {
            DatabaseStorageInfo? info;
            try
            {
                lifecycle = await store.AcquireDatabaseLifecycleGateAsync(db.ProjectId, db.Name, ct);
                info = await CopyAndVerifyAsync(job, count => Interlocked.Add(ref copied, count), ct);
            }
            finally
            {
                await heartbeat.CancelAsync();
                await renewal;
            }

            if (info is null || ct.IsCancellationRequested)
            {
                return false;
            }

            var ready = progress with { State = "ready", DocumentsCopied = copied, DocumentsTotal = copied };
            return await store.ChangeForkAsync(db, ready, info.LastSeq, ct, info.MaxHlc);
        }
        finally
        {
            lifecycle?.Dispose();
        }

        async Task RenewAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), time, token);
                    if (!await store.ChangeForkAsync(db, progress with { DocumentsCopied = Interlocked.Read(ref copied) }, 0, token))
                    {
                        await stop.CancelAsync();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
        }
    }

    private async Task<DatabaseStorageInfo?> CopyAndVerifyAsync(ForkJob job, Func<int, long> advance, CancellationToken ct)
    {
        var db = job.Destination;
        var sourceKey = SystemStore.ResolveEngineKey(db.ProjectId, job.Source.Name);
        var key = SystemStore.ResolveEngineKey(db.ProjectId, db.Name);
        if (await store.GetDatabaseByNameAsync(db.ProjectId, job.Source.Name, ct) is not DatabaseInfo source
            || source.Id != job.Source.Id || !DatabaseReadiness.IsReady(source))
        {
            return null;
        }

        long total = 0;
        var snapshot = await engine.ReadForkSnapshotAsync(sourceKey, job.Copy,
            async (schema, token) => schema.Count == 0 || await engine.CreateSchemaAsync(key, schema, token) is CollectionsCreated,
            key, async (count, token) =>
            {
                total = advance(count);
                await Task.Delay(TimeSpan.FromMilliseconds(2), time, token);
                return true;
            }, ct);
        if (snapshot is not ForkSnapshotRead expected || expected.Documents != total)
        {
            return null;
        }

        var verified = await engine.ReadForkSnapshotAsync(key, true, static (_, _) => ValueTask.FromResult(true),
            null, static (_, _) => ValueTask.FromResult(true), ct);
        if (verified is not ForkSnapshotRead actual || actual != expected
            || await engine.GetDatabaseStorageInfoAsync(key, ct) is not DatabaseStorageInfo info)
        {
            return null;
        }

        return info;
    }
}
