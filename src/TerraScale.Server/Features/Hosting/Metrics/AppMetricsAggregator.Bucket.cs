using System.Runtime.InteropServices;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsAggregator
{
    private sealed class GaugeEntry
    {
        public long Streams;
        public long Sockets;
    }

    private sealed class GaugeLease(AppMetricsAggregator owner, AppKey key, string version, bool isSocket) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (isSocket)
            {
                owner.AddActiveSockets(key, version, -1);
            }
            else
            {
                owner.AddActiveStreams(key, version, -1);
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct BucketShard
    {
        [FieldOffset(0)] public long Requests;
        [FieldOffset(8)] public long ErrorsClient;
        [FieldOffset(16)] public long ErrorsServer;
        [FieldOffset(24)] public long ErrorsTimeout;
        [FieldOffset(32)] public long ErrorsLimit;
        [FieldOffset(40)] public long ErrorsFault;
        [FieldOffset(48)] public long ErrorsOther;
        [FieldOffset(56)] public long DurationSumUs;
        [FieldOffset(64)] public long MaxDurationUs;
        [FieldOffset(72)] public long ProcessorUs;
        [FieldOffset(80)] public long BytesIn;
        [FieldOffset(88)] public long BytesOut;
        [FieldOffset(96)] public long PeakActiveStreams;
        [FieldOffset(104)] public long PeakActiveSockets;
        [FieldOffset(112)] public int BackgroundRuns;
        [FieldOffset(116)] public int BackgroundFailures;
        [FieldOffset(120)] public int DeadLetters;
        [FieldOffset(124)] public int InFlight;
    }

    private sealed class Bucket(AppMetricKey key)
    {
        public readonly AppMetricKey Key = key;
        public readonly BucketShard[] Shards = new BucketShard[ShardCount];
        public readonly long[] Histogram = new long[ShardCount * AppDurationHistogram.BucketCount];
        public int Queued;
        public int Retired;

        public bool HasInFlight()
        {
            for (var i = 0; i < Shards.Length; i++)
            {
                if (Volatile.Read(ref Shards[i].InFlight) != 0)
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsEmpty()
        {
            for (var i = 0; i < Shards.Length; i++)
            {
                ref var shard = ref Shards[i];
                if (Volatile.Read(ref shard.Requests) != 0
                    || Volatile.Read(ref shard.DurationSumUs) != 0
                    || Volatile.Read(ref shard.ProcessorUs) != 0
                    || Volatile.Read(ref shard.BytesIn) != 0
                    || Volatile.Read(ref shard.BytesOut) != 0
                    || Volatile.Read(ref shard.PeakActiveStreams) != 0
                    || Volatile.Read(ref shard.PeakActiveSockets) != 0
                    || Volatile.Read(ref shard.BackgroundRuns) != 0
                    || Volatile.Read(ref shard.DeadLetters) != 0)
                {
                    return false;
                }
            }

            for (var i = 0; i < Histogram.Length; i++)
            {
                if (Volatile.Read(ref Histogram[i]) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        public AppMetricTotals? DrainTotals() => Collect(drain: true);

        public AppMetricTotals? SnapshotTotals() => Collect(drain: false);

        private AppMetricTotals? Collect(bool drain)
        {
            var totals = new AppMetricTotals();
            var hasHist = false;
            for (var s = 0; s < Shards.Length; s++)
            {
                ref var shard = ref Shards[s];
                totals.Requests += drain ? Interlocked.Exchange(ref shard.Requests, 0) : Volatile.Read(ref shard.Requests);
                totals.ErrorsClient += drain ? Interlocked.Exchange(ref shard.ErrorsClient, 0) : Volatile.Read(ref shard.ErrorsClient);
                totals.ErrorsServer += drain ? Interlocked.Exchange(ref shard.ErrorsServer, 0) : Volatile.Read(ref shard.ErrorsServer);
                totals.ErrorsTimeout += drain ? Interlocked.Exchange(ref shard.ErrorsTimeout, 0) : Volatile.Read(ref shard.ErrorsTimeout);
                totals.ErrorsLimit += drain ? Interlocked.Exchange(ref shard.ErrorsLimit, 0) : Volatile.Read(ref shard.ErrorsLimit);
                totals.ErrorsFault += drain ? Interlocked.Exchange(ref shard.ErrorsFault, 0) : Volatile.Read(ref shard.ErrorsFault);
                totals.ErrorsOther += drain ? Interlocked.Exchange(ref shard.ErrorsOther, 0) : Volatile.Read(ref shard.ErrorsOther);
                totals.DurationSumUs += drain ? Interlocked.Exchange(ref shard.DurationSumUs, 0) : Volatile.Read(ref shard.DurationSumUs);
                var maxDur = drain ? Interlocked.Exchange(ref shard.MaxDurationUs, 0) : Volatile.Read(ref shard.MaxDurationUs);
                if (maxDur > totals.MaxDurationUs) { totals.MaxDurationUs = maxDur; }
                totals.ProcessorUs += drain ? Interlocked.Exchange(ref shard.ProcessorUs, 0) : Volatile.Read(ref shard.ProcessorUs);
                totals.BytesIn += drain ? Interlocked.Exchange(ref shard.BytesIn, 0) : Volatile.Read(ref shard.BytesIn);
                totals.BytesOut += drain ? Interlocked.Exchange(ref shard.BytesOut, 0) : Volatile.Read(ref shard.BytesOut);
                var peakStreams = drain ? Interlocked.Exchange(ref shard.PeakActiveStreams, 0) : Volatile.Read(ref shard.PeakActiveStreams);
                if (peakStreams > totals.PeakActiveStreams) { totals.PeakActiveStreams = peakStreams; }
                var peakSockets = drain ? Interlocked.Exchange(ref shard.PeakActiveSockets, 0) : Volatile.Read(ref shard.PeakActiveSockets);
                if (peakSockets > totals.PeakActiveSockets) { totals.PeakActiveSockets = peakSockets; }
                totals.BackgroundRuns += drain ? Interlocked.Exchange(ref shard.BackgroundRuns, 0) : Volatile.Read(ref shard.BackgroundRuns);
                totals.BackgroundFailures += drain ? Interlocked.Exchange(ref shard.BackgroundFailures, 0) : Volatile.Read(ref shard.BackgroundFailures);
                totals.DeadLetters += drain ? Interlocked.Exchange(ref shard.DeadLetters, 0) : Volatile.Read(ref shard.DeadLetters);

                var offset = s * AppDurationHistogram.BucketCount;
                for (var i = 0; i < AppDurationHistogram.BucketCount; i++)
                {
                    var count = drain ? Interlocked.Exchange(ref Histogram[offset + i], 0) : Volatile.Read(ref Histogram[offset + i]);
                    if (count != 0)
                    {
                        totals.Histogram[i] += count;
                        hasHist = true;
                    }
                }
            }

            return hasHist || !totals.IsEmpty ? totals : null;
        }
    }
}
