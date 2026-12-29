using System.Buffers;
using NATS.Client.Core;

namespace TerraScale.Server.Features.Channels;

public sealed partial class ChannelHub
{
    private sealed class ChannelRelaySubscription(
        ChannelHub hub,
        NatsConnection connection,
        ChannelTopic topic,
        int generation,
        CancellationToken cancellationToken)
        : NatsSubBase(connection, connection.SubscriptionManager, topic.Subject, queueGroup: null, opts: null, cancellationToken), IAsyncDisposable
    {
        private readonly Lock _wakeLock = new();
        private readonly List<ChannelConnection> _wakeList = [];
        private readonly int _batchLimit = Math.Clamp(hub._config.SendQueueFrames / 4, 1, 128);
        private byte[]? _slab;
        private int _slabOffset;
        private long _lastBroadcastTicks;
        private int _batchCount;
        private bool _flushQueued;

        protected override ValueTask ReceiveInternalAsync(
            string subject,
            string? replyTo,
            ReadOnlySequence<byte>? headersBuffer,
            ReadOnlySequence<byte> payloadBuffer)
        {
            hub.HandleRelaySequence(topic, generation, in payloadBuffer, ref _slab, ref _slabOffset, ref _lastBroadcastTicks, this);
            return ValueTask.CompletedTask;
        }

        internal void EnqueueBurst(ChannelConnection[] receivers, in OutboundFrame frame)
        {
            bool flushNow;
            var scheduleFlush = false;
            lock (_wakeLock)
            {
                FanoutDeferred(receivers, in frame, null, _wakeList, hub);
                flushNow = ++_batchCount >= _batchLimit;
                if (flushNow)
                {
                    _batchCount = 0;
                }
                else if (!_flushQueued && _wakeList.Count > 0)
                {
                    _flushQueued = true;
                    scheduleFlush = true;
                }
            }

            if (flushNow)
            {
                FlushWakes();
            }
            else if (scheduleFlush)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static sub => sub.FlushWakes(), this, preferLocal: false);
            }
        }

        private void FlushWakes()
        {
            ChannelConnection? single = null;
            ChannelConnection[]? toWake = null;
            var count = 0;
            lock (_wakeLock)
            {
                _flushQueued = false;
                _batchCount = 0;
                count = _wakeList.Count;
                if (count == 1)
                {
                    single = _wakeList[0];
                    _wakeList.Clear();
                }
                else if (count > 1)
                {
                    toWake = ArrayPool<ChannelConnection>.Shared.Rent(count);
                    _wakeList.CopyTo(toWake);
                    _wakeList.Clear();
                }
            }

            if (single is not null)
            {
                single.FlushSignal();
                return;
            }

            if (toWake is null)
            {
                return;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    toWake[i].FlushSignal();
                }
            }
            finally
            {
                ArrayPool<ChannelConnection>.Shared.Return(toWake, clearArray: true);
            }
        }

        protected override void TryComplete() => FlushWakes();
    }
}
