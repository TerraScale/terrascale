using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace TerraScale.AppHost;

internal sealed record WanRouteStats(string FromNode, string ToNode, int ListenPort, double OneWayMs, long Connections, long BytesToPeer, long BytesFromPeer);

internal sealed class WanLatencyProxy(IReadOnlyList<WanRoute> routes, TimeProvider timeProvider) : IAsyncDisposable
{
    private const int ChunkBytes = 64 * 1024;
    private const int QueuedChunks = 256;

    private static readonly TimeSpan RelayDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptLoops = [];
    private readonly ConcurrentDictionary<Task, byte> _relays = new();
    private readonly RouteCounters[] _counters = [.. routes.Select(static _ => new RouteCounters())];

    public IReadOnlyList<WanRoute> Routes => routes;

    public void Start()
    {
        for (var i = 0; i < routes.Count; i++)
        {
            var listener = new TcpListener(IPAddress.Loopback, routes[i].ListenPort);
            listener.Start();
            _listeners.Add(listener);
            _acceptLoops.Add(AcceptLoopAsync(listener, routes[i], _counters[i], _stop.Token));
        }
    }

    public IReadOnlyList<WanRouteStats> Snapshot()
    {
        var stats = new WanRouteStats[routes.Count];
        for (var i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            var counters = _counters[i];
            stats[i] = new WanRouteStats(
                route.FromNode,
                route.ToNode,
                route.ListenPort,
                route.OneWay.TotalMilliseconds,
                Interlocked.Read(ref counters.Connections),
                Interlocked.Read(ref counters.BytesToPeer),
                Interlocked.Read(ref counters.BytesFromPeer));
        }

        return stats;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var listener in _listeners)
        {
            listener.Stop();
        }

        await Task.WhenAll(_acceptLoops);
        try
        {
            await Task.WhenAll(_relays.Keys).WaitAsync(RelayDrainTimeout, timeProvider);
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"wan-proxy: {_relays.Count} relay(s) still running after {RelayDrainTimeout.TotalSeconds:0}s");
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, WanRoute route, RouteCounters counters, CancellationToken cancellationToken)
    {
        while (await AcceptAsync(listener, cancellationToken) is { } client)
        {
            Interlocked.Increment(ref counters.Connections);
            Track(RelayAsync(client, route, counters, cancellationToken));
        }
    }

    private void Track(Task relay)
    {
        _relays.TryAdd(relay, 0);
        relay.ContinueWith(
            task =>
            {
                _relays.TryRemove(task, out _);
                return task.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task<Socket?> AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            return await listener.AcceptSocketAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private async Task RelayAsync(Socket client, WanRoute route, RouteCounters counters, CancellationToken cancellationToken)
    {
        using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        client.NoDelay = true;
        using (client)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!await GuardAsync(upstream.ConnectAsync(IPAddress.Loopback, route.TargetPort, linked.Token).AsTask(), linked))
            {
                return;
            }

            await using var clientStream = new NetworkStream(client, ownsSocket: false);
            await using var upstreamStream = new NetworkStream(upstream, ownsSocket: false);
            var toPeer = CreateQueue();
            var fromPeer = CreateQueue();
            var token = linked.Token;
            try
            {
                await Task.WhenAll(
                    GuardAsync(ReadChunksAsync(clientStream, toPeer.Writer, route.OneWay, token), linked),
                    GuardAsync(DeliverChunksAsync(toPeer.Reader, upstreamStream, upstream, bytes => Interlocked.Add(ref counters.BytesToPeer, bytes), token), linked),
                    GuardAsync(ReadChunksAsync(upstreamStream, fromPeer.Writer, route.OneWay, token), linked),
                    GuardAsync(DeliverChunksAsync(fromPeer.Reader, clientStream, client, bytes => Interlocked.Add(ref counters.BytesFromPeer, bytes), token), linked));
            }
            finally
            {
                ReturnQueued(toPeer.Reader);
                ReturnQueued(fromPeer.Reader);
            }
        }
    }

    private static void ReturnQueued(ChannelReader<DelayedChunk> reader)
    {
        while (reader.TryRead(out var chunk))
        {
            ArrayPool<byte>.Shared.Return(chunk.Buffer);
        }
    }

    private static Channel<DelayedChunk> CreateQueue() =>
        Channel.CreateBounded<DelayedChunk>(new BoundedChannelOptions(QueuedChunks)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });

    private static async Task<bool> GuardAsync(Task operation, CancellationTokenSource linked)
    {
        try
        {
            await operation;
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException)
        {
            await linked.CancelAsync();
            return false;
        }
    }

    private async Task ReadChunksAsync(NetworkStream source, ChannelWriter<DelayedChunk> writer, TimeSpan oneWay, CancellationToken cancellationToken)
    {
        var lastDeliverAt = 0L;
        while (true)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
            var queued = false;
            try
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, ChunkBytes), cancellationToken);
                if (read == 0)
                {
                    writer.Complete();
                    return;
                }

                var jitter = RegionTopology.Jitter * ((Random.Shared.NextDouble() * 2) - 1);
                var delay = oneWay + jitter;
                var deliverAt = Math.Max(lastDeliverAt, timeProvider.GetTimestamp() + (long)(delay.TotalSeconds * timeProvider.TimestampFrequency));
                lastDeliverAt = deliverAt;
                await writer.WriteAsync(new DelayedChunk(buffer, read, deliverAt), cancellationToken);
                queued = true;
            }
            finally
            {
                if (!queued)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    private async Task DeliverChunksAsync(
        ChannelReader<DelayedChunk> reader,
        NetworkStream destination,
        Socket destinationSocket,
        Action<long> count,
        CancellationToken cancellationToken)
    {
        await foreach (var chunk in reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                var remaining = chunk.DeliverAt - timeProvider.GetTimestamp();
                if (remaining > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds((double)remaining / timeProvider.TimestampFrequency), timeProvider, cancellationToken);
                }

                await destination.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length), cancellationToken);
                count(chunk.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }
        }

        destinationSocket.Shutdown(SocketShutdown.Send);
    }

    private readonly record struct DelayedChunk(byte[] Buffer, int Length, long DeliverAt);

    private sealed class RouteCounters
    {
        public long Connections;
        public long BytesToPeer;
        public long BytesFromPeer;
    }
}
