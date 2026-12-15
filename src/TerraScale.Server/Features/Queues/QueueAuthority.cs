using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using NATS.Net;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority(
    ServerConfig config,
    PeerDiscovery discovery,
    RegionProxyClient proxy,
    ILogger<QueueAuthority> logger,
    TimeProvider time,
    INatsConnection? nats = null)
{
    private INatsKVStore? _owners;
    private readonly record struct OwnerKey(string ProjectId, string DatabaseId, string Server, ulong ClientId);
    private readonly SingleFlightCache<DatabaseInfo, string?> _connecting =
        new(time, TimeSpan.Zero, 0, static _ => false);
    private readonly SingleFlightCache<OwnerKey, string?> _activeLookups =
        new(time, TimeSpan.FromSeconds(15), 4096, static value => !string.IsNullOrEmpty(value));
    internal int Replicas { get; } = config.IsProduction || Environment.GetEnvironmentVariable("TS_NATS_REPLICAS") == "3" ? 3 : 1;

    public async ValueTask<bool> IsLocalAsync(DatabaseInfo database, CancellationToken cancellationToken) =>
        DatabaseRegions.AllowsRegion(database.Regions, config.Region) &&
        string.Equals(await OwnerAsync(database, cancellationToken), config.Node, StringComparison.Ordinal);

    internal async ValueTask<string?> OwnerAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (database.IsPlatform || PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name)) { return null; }
        var localAllowed = DatabaseRegions.AllowsRegion(database.Regions, config.Region);
        if (nats is null)
        {
            return !discovery.IsConfigured && localAllowed ? config.Node : null;
        }

        if (nats.ConnectionState == NatsConnectionState.Reconnecting) { return null; }
        cancellationToken.ThrowIfCancellationRequested();
        var server = nats.ServerInfo;
        if (server is null || nats.ConnectionState != NatsConnectionState.Open)
        {
            var initial = _connecting.GetOrStart(database, (Authority: this, Connection: nats, LocalAllowed: localAllowed),
                static (state, db) => state.Authority.LookupAsync(state.Connection, db, state.LocalAllowed));
            return await initial.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var key = new OwnerKey(database.ProjectId, database.Id, server.Id, server.ClientId);
        var lookup = _activeLookups.GetOrStart(key, (Authority: this, Connection: nats, Database: database, LocalAllowed: localAllowed),
            static (state, _) => state.Authority.LookupAsync(state.Connection, state.Database, state.LocalAllowed));
        var owner = await lookup.WaitAsync(cancellationToken).ConfigureAwait(false);
        return nats.ConnectionState == NatsConnectionState.Open && nats.ServerInfo is { } active
            && active.ClientId == key.ClientId && active.Id == key.Server ? owner : null;
    }

    private async ValueTask<string?> LookupAsync(INatsConnection connection, DatabaseInfo database, bool localAllowed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
        try
        {
            return await ResolveAsync(connection, database, localAllowed, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            Volatile.Write(ref _owners, null);
            LogUnavailable(logger, ex.GetType().Name);
            return null;
        }
    }

    private async Task<string?> ResolveAsync(INatsConnection connection, DatabaseInfo database, bool localAllowed, CancellationToken cancellationToken)
    {
        var store = Volatile.Read(ref _owners);
        if (store is null)
        {
            var kv = connection.CreateKeyValueStoreContext();
            store = await kv.CreateStoreAsync(new NatsKVConfig("TS_QUEUE_OWNERS")
            {
                NumberOfReplicas = Replicas,
            }, cancellationToken);
            Interlocked.CompareExchange(ref _owners, store, null);
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{database.ProjectId}:{database.Id}")));
        var existing = await store.TryGetEntryAsync<string>(key, cancellationToken: cancellationToken);
        if (existing.Success) { return existing.Value.Value; }

        var candidate = localAllowed ? config.Node : discovery.GetPeers()
            .FirstOrDefault(p => DatabaseRegions.AllowsRegion(database.Regions, p.Region))?.Node;
        if (candidate is null) { return null; }
        var created = await store.TryCreateAsync(key, candidate, cancellationToken: cancellationToken);
        if (created.Success) { return candidate; }
        var raced = await store.TryGetEntryAsync<string>(key, cancellationToken: cancellationToken);
        return raced.Success ? raced.Value.Value : null;
    }

    internal async ValueTask<IResult?> ForwardAsync(HttpContext context, DatabaseInfo database, TransactionRequest? transaction, CancellationToken cancellationToken)
    {
        var owner = await OwnerAsync(database, cancellationToken);
        if (owner == config.Node && DatabaseRegions.AllowsRegion(database.Regions, config.Region))
        {
            context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id));
            return null;
        }
        if (owner is null || owner == config.Node || discovery.Find(owner) is not { } peer
            || !DatabaseRegions.AllowsRegion(database.Regions, peer.Region) || context.Request.Headers.ContainsKey(Hop))
        {
            return Unavailable();
        }
        var request = context.Request;
        var body = request.Body;
        var length = request.ContentLength;
        request.Headers[Hop] = "1";
        try
        {
            if (transaction is not null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(transaction, ServerJson.Options);
                request.Body = new MemoryStream(bytes, writable: false);
                request.ContentLength = bytes.Length;
            }
            var result = await proxy.ForwardAsync(context, peer, database.Regions, cancellationToken);
            return result switch
            {
                RegionProxied => Results.Empty,
                RegionProxyTransportFailed => Unavailable(),
            };
        }
        finally
        {
            request.Body = body;
            request.ContentLength = length;
            request.Headers.Remove(Hop);
        }
    }

    private const string Hop = "X-TerraScale-Queue-Hop";

    internal static IResult Unavailable() =>
        RequestAuth.ErrorResult(503, "queue_owner_unavailable", "The database queue owner is unavailable. Retry when it is reachable.");

    [LoggerMessage(7401, LogLevel.Warning, "Queue coordination unavailable ({ErrorKind})")]
    private static partial void LogUnavailable(ILogger logger, string errorKind);
}

internal sealed record LocalQueueOwner(string ProjectId, string DatabaseId);
