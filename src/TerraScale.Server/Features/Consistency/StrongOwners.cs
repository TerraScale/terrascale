using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Net;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

internal sealed class StrongOwners(INatsConnection nats, int replicas, TimeProvider time)
{
    private const string BucketName = "TS_STRONG_OWNERS";
    private const string ChangePrefix = "change.";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(4);

    private INatsKVStore? _store;

    public async ValueTask<StrongEntryOutcome> GetAsync(string key, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(CallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var store = await StoreAsync(linked.Token).ConfigureAwait(false);
            var read = await store.TryGetEntryAsync<byte[]>(key, cancellationToken: linked.Token).ConfigureAwait(false);
            if (!read.Success)
            {
                return read.Error is NatsKVKeyNotFoundException or NatsKVKeyDeletedException
                    ? new StrongEntryMissing(null)
                    : Unreachable(read.Error);
            }

            var entry = read.Value;
            if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || entry.Value is not { Length: > 0 } bytes)
            {
                return new StrongEntryMissing(entry.Revision);
            }

            return JsonSerializer.Deserialize<StrongOwner>(bytes, ServerJson.Options) is { Owner.Length: > 0 } owner
                ? new StrongEntryFound(owner, entry.Revision)
                : new StrongStoreUnreachable("The recorded owner cannot be read.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsBrokerFault(ex))
        {
            return Unreachable(ex);
        }
    }

    public async ValueTask<StrongEntryOutcome> SwapAsync(string key, StrongOwner next, ulong? expectedRevision, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(CallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, ServerJson.Options);
        try
        {
            var store = await StoreAsync(linked.Token).ConfigureAwait(false);
            var written = expectedRevision is { } revision
                ? await store.TryUpdateAsync(key, payload, revision, cancellationToken: linked.Token).ConfigureAwait(false)
                : await store.TryCreateAsync(key, payload, cancellationToken: linked.Token).ConfigureAwait(false);
            if (written.Success)
            {
                return new StrongEntryWritten(next, written.Value);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsBrokerFault(ex))
        {
            Volatile.Write(ref _store, null);
        }

        return await GetAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(CallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var store = await StoreAsync(linked.Token).ConfigureAwait(false);
            await store.PurgeAsync(key, cancellationToken: linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsBrokerFault(ex))
        {
            Volatile.Write(ref _store, null);
            return false;
        }
    }

    public async ValueTask<StrongChangeSeen?> GetChangeAsync(string key, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(CallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var store = await StoreAsync(linked.Token).ConfigureAwait(false);
            var read = await store.TryGetEntryAsync<byte[]>(ChangePrefix + key, cancellationToken: linked.Token).ConfigureAwait(false);
            if (!read.Success)
            {
                return read.Error is NatsKVKeyNotFoundException or NatsKVKeyDeletedException ? new StrongChangeSeen(null, null) : null;
            }

            return read.Value is { Operation: NatsKVOperation.Put, Value: { Length: > 0 } bytes }
                ? new StrongChangeSeen(JsonSerializer.Deserialize<StrongChange>(bytes, ServerJson.Options), read.Value.Revision)
                : new StrongChangeSeen(null, read.Value.Revision);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsBrokerFault(ex))
        {
            Volatile.Write(ref _store, null);
            return null;
        }
    }

    public async ValueTask<StrongChangeSeen?> SwapChangeAsync(string key, StrongChange next, ulong? expectedRevision, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(CallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, ServerJson.Options);
        try
        {
            var store = await StoreAsync(linked.Token).ConfigureAwait(false);
            var written = expectedRevision is { } revision
                ? await store.TryUpdateAsync(ChangePrefix + key, payload, revision, cancellationToken: linked.Token).ConfigureAwait(false)
                : await store.TryCreateAsync(ChangePrefix + key, payload, cancellationToken: linked.Token).ConfigureAwait(false);
            if (written.Success)
            {
                return new StrongChangeSeen(next, written.Value);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsBrokerFault(ex))
        {
            Volatile.Write(ref _store, null);
        }

        return await GetChangeAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<INatsKVStore> StoreAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _store) is { } known)
        {
            return known;
        }

        var context = nats.CreateKeyValueStoreContext();
        INatsKVStore store;
        try
        {
            store = await context.CreateStoreAsync(new NatsKVConfig(BucketName) { NumberOfReplicas = replicas }, cancellationToken).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code is 400 or 409)
        {
            store = await context.GetStoreAsync(BucketName, cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _store, store);
        return store;
    }

    private StrongEntryOutcome Unreachable(Exception error)
    {
        Volatile.Write(ref _store, null);
        return new StrongStoreUnreachable(error.GetType().Name);
    }

    private static bool IsBrokerFault(Exception ex) =>
        ex is NatsException or TimeoutException or IOException or OperationCanceledException or JsonException or InvalidOperationException;
}
