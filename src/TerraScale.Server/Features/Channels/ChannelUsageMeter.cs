using System.Collections.Concurrent;
using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server.Features.Channels;

internal readonly record struct ChannelMeterKey(string ProjectId, string DatabaseId);

internal sealed class ChannelMeterBucket
{
    public long Operations;
    public long FramesIn;
    public long FramesOut;
    public long BytesIn;
    public long BytesOut;
    public long Errors;
    public long RateLimited;
    public long SlowConsumers;
    public long QuotaRejected;
}

public sealed record ChannelTrafficCounters(
    long MessagesIn,
    long MessagesOut,
    long BytesIn,
    long BytesOut,
    long Errors,
    long RateLimited,
    long SlowConsumers,
    long QuotaRejected);

public sealed class ChannelUsageMeter(TimeProvider timeProvider, MetricsAggregator? aggregator = null)
{
    internal static readonly string ChannelMessagesEndpoint = EndpointNames.KeyOf(EndpointGroups.Realtime, "WS", "/databases/{database}/channels/socket/messages");

    private readonly ConcurrentDictionary<ChannelMeterKey, ChannelMeterBucket> _pending = new();
    private long _messagesIn;
    private long _messagesOut;
    private long _bytesIn;
    private long _bytesOut;
    private long _errors;
    private long _rateLimited;
    private long _slowConsumers;
    private long _quotaRejected;
    private long _capacityRejected;
    private long _originRejected;
    private long _protocolErrors;

    public long MessagesIn => Interlocked.Read(ref _messagesIn);
    public long MessagesOut => Interlocked.Read(ref _messagesOut);
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    public long BytesOut => Interlocked.Read(ref _bytesOut);
    public long Errors => Interlocked.Read(ref _errors);
    public long RateLimited => Interlocked.Read(ref _rateLimited);
    public long SlowConsumers => Interlocked.Read(ref _slowConsumers);
    public long QuotaRejected => Interlocked.Read(ref _quotaRejected);
    public long CapacityRejected => Interlocked.Read(ref _capacityRejected);
    public long OriginRejected => Interlocked.Read(ref _originRejected);
    public long ProtocolErrors => Interlocked.Read(ref _protocolErrors);

    public void RecordInbound(ChannelScope scope, long operations, long frames, long bytesIn)
    {
        if (operations <= 0 && frames <= 0 && bytesIn <= 0)
        {
            return;
        }

        if (frames > 0) { Interlocked.Add(ref _messagesIn, frames); }
        if (bytesIn > 0) { Interlocked.Add(ref _bytesIn, bytesIn); }
        var bucket = _pending.GetOrAdd(new ChannelMeterKey(scope.ProjectId, scope.DatabaseId), static _ => new ChannelMeterBucket());
        if (operations > 0) { Interlocked.Add(ref bucket.Operations, operations); }
        if (frames > 0) { Interlocked.Add(ref bucket.FramesIn, frames); }
        if (bytesIn > 0) { Interlocked.Add(ref bucket.BytesIn, bytesIn); }
    }

    public void RecordOutbound(ChannelScope scope, long frames, long bytesOut)
    {
        if (frames <= 0 && bytesOut <= 0)
        {
            return;
        }

        if (frames > 0) { Interlocked.Add(ref _messagesOut, frames); }
        if (bytesOut > 0) { Interlocked.Add(ref _bytesOut, bytesOut); }
        var bucket = _pending.GetOrAdd(new ChannelMeterKey(scope.ProjectId, scope.DatabaseId), static _ => new ChannelMeterBucket());
        if (frames > 0) { Interlocked.Add(ref bucket.FramesOut, frames); }
        if (bytesOut > 0) { Interlocked.Add(ref bucket.BytesOut, bytesOut); }
    }

    public void RecordError(ChannelScope? scope, string kind)
    {
        Interlocked.Increment(ref _errors);
        switch (kind)
        {
            case "rate_limited":
                Interlocked.Increment(ref _rateLimited);
                break;
            case "slow_consumer":
            case "memory_pressure":
                Interlocked.Increment(ref _slowConsumers);
                break;
            case "quota_exceeded":
                Interlocked.Increment(ref _quotaRejected);
                break;
            case "capacity_exceeded":
                Interlocked.Increment(ref _capacityRejected);
                break;
            case "origin_rejected":
                Interlocked.Increment(ref _originRejected);
                break;
            case "protocol_error":
            case "fragment_timeout":
            case "invalid_message":
            case "invalid_utf8":
            case "frame_too_large":
                Interlocked.Increment(ref _protocolErrors);
                break;
        }

        if (scope is null)
        {
            return;
        }

        var bucket = _pending.GetOrAdd(new ChannelMeterKey(scope.ProjectId, scope.DatabaseId), static _ => new ChannelMeterBucket());
        Interlocked.Increment(ref bucket.Errors);
        if (kind == "rate_limited") { Interlocked.Increment(ref bucket.RateLimited); }
        else if (kind is "slow_consumer" or "memory_pressure") { Interlocked.Increment(ref bucket.SlowConsumers); }
        else if (kind == "quota_exceeded") { Interlocked.Increment(ref bucket.QuotaRejected); }
    }

    public void Flush()
    {
        if (aggregator is null || _pending.IsEmpty)
        {
            return;
        }

        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        foreach (var (key, bucket) in _pending)
        {
            var ops = Interlocked.Exchange(ref bucket.Operations, 0);
            var fin = Interlocked.Exchange(ref bucket.FramesIn, 0);
            var fout = Interlocked.Exchange(ref bucket.FramesOut, 0);
            var bin = Interlocked.Exchange(ref bucket.BytesIn, 0);
            var bout = Interlocked.Exchange(ref bucket.BytesOut, 0);
            var errs = Interlocked.Exchange(ref bucket.Errors, 0);
            var rate = Interlocked.Exchange(ref bucket.RateLimited, 0);
            var slow = Interlocked.Exchange(ref bucket.SlowConsumers, 0);
            var quota = Interlocked.Exchange(ref bucket.QuotaRejected, 0);
            if (ops == 0 && fin == 0 && fout == 0 && bin == 0 && bout == 0 && errs == 0)
            {
                _pending.TryRemove(new KeyValuePair<ChannelMeterKey, ChannelMeterBucket>(key, bucket));
                continue;
            }

            if (ops > 0 || fin > 0 || fout > 0 || bin > 0 || bout > 0)
            {
                var metricKey = new MetricBucketKey(minute, key.ProjectId, key.DatabaseId, EndpointGroups.Realtime, aggregator.Region, ChannelMessagesEndpoint);
                var status = errs > 0 && ops == 0 && fin == 0 && fout == 0 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status200OK;
                aggregator.Record(metricKey, 0, status, 0, bin, bout,
                    new OriginUsage(ops, 0, 0, fin + fout, bin, bout));
            }

            if (rate > 0 || slow > 0 || quota > 0)
            {
                var errKey = new MetricBucketKey(minute, key.ProjectId, key.DatabaseId, EndpointGroups.Realtime, aggregator.Region, ChannelMessagesEndpoint);
                aggregator.Record(errKey, rate + slow + quota, quota > 0 ? StatusCodes.Status402PaymentRequired : StatusCodes.Status429TooManyRequests, 0, 0, 0, default);
            }
        }
    }

    public ChannelTrafficCounters Snapshot() => new(
        MessagesIn,
        MessagesOut,
        BytesIn,
        BytesOut,
        Errors,
        RateLimited,
        SlowConsumers,
        QuotaRejected);
}
