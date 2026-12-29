using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Functions.Host;

public sealed record EgressRecord(string ProjectId, string Month, string Node, long Bytes);

public sealed record EgressAllowed;

public sealed record EgressExhausted(string Message);

public readonly union EgressCheck(EgressAllowed, EgressExhausted, StoreFailed);

public sealed record EgressReservation(FunctionEgress Owner, string Key, string ProjectId, string Plan, long ReservedBytes, long AllowedResponseBytes) : IDisposable
{
    private int settled;

    public long Complete(long actualBytes) =>
        Interlocked.Exchange(ref settled, 1) == 0 ? Owner.Settle(Key, ReservedBytes, Math.Max(0, actualBytes), Plan) : 0;

    public void Dispose() => _ = Complete(0);
}

public readonly union EgressReserveOutcome(EgressReservation, EgressExhausted, StoreFailed);

public sealed class FunctionEgress(FunctionStore store, DocumentEngine engine, TimeProvider time) : IDisposable
{
    public const long CappedAllowanceBytes = 1L << 30;
    public const long IncludedBytes = 10L << 30;
    public const long ProCapBytes = 100L << 30;
    public const long ScaleCapBytes = 250L << 30;
    public const long EnterpriseCapBytes = 500L << 30;
    public const long MebibyteBytes = 1L << 20;
    private const long EarlyFlushBytes = 1L << 20;

    private static readonly TimeSpan RemoteRefresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Tally> tallies = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim flushing = new(1, 1);
    private readonly string node = NodeKey(engine.NodeId);
    private DateTimeOffset lastFlush = DateTimeOffset.MinValue;

    public static bool Capped(string plan) => !FunctionBudgets.Paid(plan);

    public static long CapBytes(string plan) => plan switch
    {
        "pro" => ProCapBytes,
        "scale" => ScaleCapBytes,
        "enterprise" or "platform" => EnterpriseCapBytes,
        _ => CappedAllowanceBytes,
    };

    public static long StartedMebibytesAbove(long bytes) =>
        bytes <= IncludedBytes ? 0 : ((bytes - IncludedBytes) + MebibyteBytes - 1) / MebibyteBytes;

    public async ValueTask<EgressReserveOutcome> ReserveAsync(string projectId, string plan, long requestBytes, long maxResponseBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var month = Month();
        if (await LoadAsync(projectId, month, cancellationToken) is StoreFailed failed)
        {
            return failed;
        }

        await FlushIfDueAsync(cancellationToken);
        var key = Key(projectId, month);
        var cap = CapBytes(plan);
        lock (gate)
        {
            if (!tallies.TryGetValue(key, out var tally))
            {
                tally = new Tally(projectId, month, 0, 0, time.GetUtcNow());
                tallies[key] = tally;
            }

            var remaining = cap - (tally.Local + tally.Remote + tally.Reserved);
            if (remaining < requestBytes)
            {
                return new EgressExhausted(Capped(plan)
                    ? $"This project has used its {cap >> 30} GiB of fetch egress for this month on the {plan} plan. Fetches resume next month, or upgrade to Pro for 10 GiB included and metered use above it."
                    : $"This project has reached the {cap >> 30} GiB monthly fetch egress limit on the {plan} plan.");
            }

            var allowedResponse = Math.Min(Math.Max(0, maxResponseBytes), remaining - requestBytes);
            var reserved = requestBytes + allowedResponse;
            tally.Reserved += reserved;
            return new EgressReservation(this, key, projectId, plan, reserved, allowedResponse);
        }
    }

    internal long Settle(string key, long reservedBytes, long actualBytes, string plan)
    {
        long billed;
        bool flushNow;
        lock (gate)
        {
            if (!tallies.TryGetValue(key, out var tally))
            {
                return 0;
            }

            tally.Reserved = Math.Max(0, tally.Reserved - reservedBytes);
            if (actualBytes <= 0)
            {
                return 0;
            }

            var before = tally.Local + tally.Remote;
            tally.Local += actualBytes;
            tally.Unflushed += actualBytes;
            tally.Dirty = true;
            flushNow = tally.Unflushed >= EarlyFlushBytes;
            billed = Capped(plan) ? 0 : StartedMebibytesAbove(before + actualBytes) - StartedMebibytesAbove(before);
        }

        if (flushNow)
        {
            _ = FlushSafeAsync();
        }

        return billed;
    }

    private async Task FlushSafeAsync()
    {
        try
        {
            await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
        }
    }

    public async ValueTask<EgressCheck> CheckAsync(string projectId, string plan, long pendingBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var month = Month();
        if (await LoadAsync(projectId, month, cancellationToken) is StoreFailed failed)
        {
            return failed;
        }

        await FlushIfDueAsync(cancellationToken);
        var cap = CapBytes(plan);
        lock (gate)
        {
            var tally = tallies[Key(projectId, month)];
            return tally.Local + tally.Remote + tally.Reserved + pendingBytes < cap
                ? new EgressAllowed()
                : new EgressExhausted(Capped(plan)
                    ? $"This project has used its {cap >> 30} GiB of fetch egress for this month on the {plan} plan. Fetches resume next month, or upgrade to Pro for 10 GiB included and metered use above it."
                    : $"This project has reached the {cap >> 30} GiB monthly fetch egress limit on the {plan} plan.");
        }
    }

    public long Record(string projectId, string plan, long bytes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (bytes <= 0)
        {
            return 0;
        }

        var key = Key(projectId, Month());
        lock (gate)
        {
            if (!tallies.TryGetValue(key, out var tally))
            {
                tally = new Tally(projectId, Month(), 0, 0, DateTimeOffset.MinValue);
                tallies[key] = tally;
            }

            var before = tally.Local + tally.Remote;
            tally.Local += bytes;
            tally.Unflushed += bytes;
            tally.Dirty = true;
            return Capped(plan) ? 0 : StartedMebibytesAbove(before + bytes) - StartedMebibytesAbove(before);
        }
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await flushing.WaitAsync(cancellationToken);
        try
        {
            List<EgressRecord> dirty;
            var month = Month();
            lock (gate)
            {
                dirty = [.. tallies.Values.Where(static tally => tally.Dirty).Select(tally => new EgressRecord(tally.ProjectId, tally.Month, node, tally.Local))];
                foreach (var tally in tallies.Values)
                {
                    tally.Dirty = false;
                    tally.Unflushed = 0;
                }

                foreach (var stale in tallies.Where(pair => pair.Value.Month != month && !pair.Value.Dirty && pair.Value.Reserved == 0).Select(static pair => pair.Key).ToList())
                {
                    _ = tallies.Remove(stale);
                }
            }

            foreach (var record in dirty)
            {
                if (await store.PutAsync(FunctionStore.Egress, Id(record.ProjectId, record.Month, node), new StoreKeys(record.ProjectId, Tag: record.Month), record, cancellationToken) is StoreFailed)
                {
                    MarkDirty(record);
                }
            }

            lastFlush = time.GetUtcNow();
        }
        finally
        {
            flushing.Release();
        }
    }

    public void Dispose() => flushing.Dispose();

    private void MarkDirty(EgressRecord record)
    {
        lock (gate)
        {
            if (tallies.TryGetValue(Key(record.ProjectId, record.Month), out var tally))
            {
                tally.Dirty = true;
            }
        }
    }

    private async ValueTask FlushIfDueAsync(CancellationToken cancellationToken)
    {
        if (time.GetUtcNow() - lastFlush >= FlushInterval)
        {
            await FlushAsync(cancellationToken);
        }
    }

    private async ValueTask<StoreFailed?> LoadAsync(string projectId, string month, CancellationToken cancellationToken)
    {
        var key = Key(projectId, month);
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (tallies.TryGetValue(key, out var known) && now - known.RemoteAt < RemoteRefresh)
            {
                return null;
            }
        }

        var local = 0L;
        var remote = 0L;
        string? cursor = null;
        do
        {
            switch (await store.ListAsync<EgressRecord>(FunctionStore.Egress, new StoreKeys(projectId, Tag: month), 200, cursor, cancellationToken))
            {
                case StorePage<EgressRecord> page:
                    foreach (var record in page.Items)
                    {
                        if (record.Node == node)
                        {
                            local = record.Bytes;
                        }
                        else
                        {
                            remote += record.Bytes;
                        }
                    }

                    cursor = page.NextCursor;
                    break;
                case StoreFailed failed:
                    return failed;
            }
        }
        while (cursor is not null);

        lock (gate)
        {
            if (tallies.TryGetValue(key, out var tally))
            {
                tally.Local = Math.Max(tally.Local, local);
                tally.Remote = remote;
                tally.RemoteAt = now;
            }
            else
            {
                tallies[key] = new Tally(projectId, month, local, remote, now);
            }
        }

        return null;
    }

    private string Month() => time.GetUtcNow().ToString("yyyyMM", CultureInfo.InvariantCulture);

    private static string Key(string projectId, string month) => projectId + "/" + month;

    private static string Id(string projectId, string month, string node) => FunctionStore.Id(projectId, month, node);

    private static string NodeKey(string nodeId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeId)))[..16];

    private sealed class Tally(string projectId, string month, long local, long remote, DateTimeOffset remoteAt)
    {
        public string ProjectId { get; } = projectId;

        public string Month { get; } = month;

        public long Local { get; set; } = local;

        public long Remote { get; set; } = remote;

        public long Reserved { get; set; }

        public long Unflushed { get; set; }

        public DateTimeOffset RemoteAt { get; set; } = remoteAt;

        public bool Dirty { get; set; }
    }
}
