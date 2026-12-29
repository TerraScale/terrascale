using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed partial class AppRoomRelay
{
    private sealed class PeerSender(AppRoomRelay owner, PeerDescriptor peer) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Queue<RoomRelayMessage> _messages = new();
        private readonly OrderedDictionary<RoomTopic, bool> _deltas = new();
        private readonly Queue<RoomInterestUpdate> _snapshotChunks = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly CancellationTokenSource _stop = new();
        private bool _snapshotRequested;
        private TimeSpan _backoff;
        private Task? _loop;
        private int _disposed;

        public PeerDescriptor Peer { get; } = peer;

        public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

        public void EnqueueMessage(RoomRelayMessage message)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (_messages.Count >= owner._options.PeerQueueCapacity)
                {
                    _messages.Dequeue();
                    owner._metrics.RelayDroppedOldest();
                }

                _messages.Enqueue(message);
                owner._metrics.RelayEnqueued();
            }

            Wake();
        }

        public void EnqueueInterestDelta(RoomTopic topic, bool active)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (!_deltas.ContainsKey(topic) && _deltas.Count >= owner._options.MaxPendingInterestEntries)
                {
                    _deltas.RemoveAt(0);
                    owner._metrics.InterestDroppedOldest();
                }

                _deltas[topic] = active;
            }

            Wake();
        }

        public void RequestSnapshot()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _snapshotRequested = true;
            }

            Wake();
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stop.CancelAsync().ConfigureAwait(false);
            if (_loop is { } loop)
            {
                await WaitQuietlyAsync(loop, cancellationToken).ConfigureAwait(false);
            }

            _stop.Dispose();
            _signal.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _stop.Cancel();
            _stop.Dispose();
            _signal.Dispose();
        }

        private void Wake()
        {
            if (_signal.CurrentCount == 0)
            {
                try
                {
                    _signal.Release();
                }
                catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
                {
                }
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                    var delay = SelectCoalesceDelay();
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, owner._timeProvider, cancellationToken).ConfigureAwait(false);
                    }

                    while (!cancellationToken.IsCancellationRequested && TryBuildBatch(out var request, out var isSnapshot, out var hasDelta, out var messageCount))
                    {
                        var sent = await owner.SendBatchAsync(Peer, request, cancellationToken).ConfigureAwait(false);
                        if (sent)
                        {
                            _backoff = TimeSpan.Zero;
                            owner._metrics.RelayBatchesSent();
                            if (messageCount > 0)
                            {
                                owner._metrics.RelayMessagesSent(messageCount);
                            }

                            if (isSnapshot)
                            {
                                owner._metrics.InterestSnapshotsSent();
                            }
                            else if (hasDelta)
                            {
                                owner._metrics.InterestDeltasSent();
                            }
                        }
                        else
                        {
                            if (isSnapshot || hasDelta)
                            {
                                lock (_gate)
                                {
                                    _snapshotChunks.Clear();
                                    _snapshotRequested = true;
                                }
                            }

                            _backoff = _backoff == TimeSpan.Zero
                                ? owner._options.DeadPeerBackoffInitial
                                : TimeSpan.FromMilliseconds(Math.Min(_backoff.TotalMilliseconds * 2, owner._options.DeadPeerBackoffMax.TotalMilliseconds));
                            await Task.Delay(_backoff, owner._timeProvider, cancellationToken).ConfigureAwait(false);
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private TimeSpan SelectCoalesceDelay()
        {
            lock (_gate)
            {
                if (_messages.Count >= owner._options.PeerBatchSize)
                {
                    return TimeSpan.Zero;
                }

                if (_messages.Count > 0)
                {
                    return owner._options.PeerBatchDelay;
                }

                return _deltas.Count > 0 || _snapshotRequested || _snapshotChunks.Count > 0
                    ? owner._options.InterestFlushDelay
                    : TimeSpan.Zero;
            }
        }

        private bool TryBuildBatch(out RoomRelayRequest request, out bool isSnapshot, out bool hasDelta, out int messageCount)
        {
            List<RoomRelayMessage>? messages = null;
            RoomInterestUpdate? interest = null;
            isSnapshot = false;
            hasDelta = false;
            messageCount = 0;

            lock (_gate)
            {
                if (_snapshotRequested && _snapshotChunks.Count == 0)
                {
                    _snapshotRequested = false;
                    _deltas.Clear();
                    var active = owner._rooms.GetActiveRooms();
                    var chunks = RoomWireValidation.ChunkTopics(active, owner._options.MaxInboundInterestRooms);
                    var seq = owner.NextSequence();
                    for (var i = 0; i < chunks.Count; i++)
                    {
                        _snapshotChunks.Enqueue(new RoomInterestUpdate(owner._bootId, seq, true, i, chunks.Count, chunks[i], null));
                    }
                }

                if (_snapshotChunks.Count > 0)
                {
                    interest = _snapshotChunks.Dequeue();
                    isSnapshot = true;
                }
                else if (_deltas.Count > 0)
                {
                    var joins = new List<RoomTopic>();
                    var leaves = new List<RoomTopic>();
                    var limit = owner._options.MaxInboundInterestRooms;
                    var taken = 0;
                    while (_deltas.Count > 0 && taken < limit)
                    {
                        var pair = _deltas.GetAt(0);
                        _deltas.RemoveAt(0);
                        if (pair.Value)
                        {
                            joins.Add(pair.Key);
                        }
                        else
                        {
                            leaves.Add(pair.Key);
                        }

                        taken++;
                    }

                    interest = new RoomInterestUpdate(
                        owner._bootId,
                        owner.NextSequence(),
                        false,
                        0,
                        1,
                        joins.Count > 0 ? RoomWireValidation.GroupTopics(joins) : null,
                        leaves.Count > 0 ? RoomWireValidation.GroupTopics(leaves) : null);
                    hasDelta = true;
                }

                var byteBudget = owner._options.MaxBatchBytes;
                var usedBytes = 0;
                while (_messages.Count > 0 && (messages?.Count ?? 0) < owner._options.PeerBatchSize)
                {
                    var next = _messages.Peek();
                    var estimated = RoomValidation.EstimateWireBytes(next);
                    if (messages is { Count: > 0 } && usedBytes + estimated > byteBudget)
                    {
                        break;
                    }

                    _messages.Dequeue();
                    messages ??= [];
                    messages.Add(next);
                    usedBytes += estimated;
                }
            }

            messageCount = messages?.Count ?? 0;
            if (interest is null && messageCount == 0)
            {
                request = null!;
                return false;
            }

            request = new RoomRelayRequest(owner._replication.NodeId, interest, messages);
            return true;
        }
    }

}
