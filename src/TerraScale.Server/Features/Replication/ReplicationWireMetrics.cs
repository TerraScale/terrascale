namespace TerraScale.Server.Features.Replication;

public sealed record ReplicationCompressionSummary(
    string Codec,
    int ThresholdBytes,
    long PushRequests,
    long PullRequests,
    long SnapshotsStreamed,
    long BlobsStreamed,
    long UncompressedBytesSent,
    long WireBytesSent,
    long UncompressedBytesReceived,
    long WireBytesReceived,
    double SentReductionPercent,
    double ReceivedReductionPercent)
{
    public long BatchPushRequests { get; init; }

    public long BatchPullRequests { get; init; }

    public long BatchedPushItems { get; init; }

    public long BatchedPullItems { get; init; }
}

public enum ReplicationWireKind
{
    Push,
    Pull,
    Snapshot,
    Blob,
    Control,
}

public sealed class ReplicationWireMetrics
{
    private readonly long[] _requests = new long[Enum.GetValues<ReplicationWireKind>().Length];
    private long _uncompressedBytesSent;
    private long _wireBytesSent;
    private long _uncompressedBytesReceived;
    private long _wireBytesReceived;
    private long _batchPushRequests;
    private long _batchPullRequests;
    private long _batchedPushItems;
    private long _batchedPullItems;

    public void RecordSent(ReplicationWireKind kind, long uncompressedBytes, long wireBytes)
    {
        Interlocked.Increment(ref _requests[(int)kind]);
        Interlocked.Add(ref _uncompressedBytesSent, uncompressedBytes);
        Interlocked.Add(ref _wireBytesSent, wireBytes);
    }

    public void RecordReceived(long uncompressedBytes, long wireBytes)
    {
        Interlocked.Add(ref _uncompressedBytesReceived, uncompressedBytes);
        Interlocked.Add(ref _wireBytesReceived, wireBytes);
    }

    public void RecordBatchPush(int itemCount)
    {
        Interlocked.Increment(ref _batchPushRequests);
        Interlocked.Add(ref _batchedPushItems, itemCount);
    }

    public void RecordBatchPull(int itemCount)
    {
        Interlocked.Increment(ref _batchPullRequests);
        Interlocked.Add(ref _batchedPullItems, itemCount);
    }

    public ReplicationCompressionSummary Summarize()
    {
        var uncompressedSent = Interlocked.Read(ref _uncompressedBytesSent);
        var wireSent = Interlocked.Read(ref _wireBytesSent);
        var uncompressedReceived = Interlocked.Read(ref _uncompressedBytesReceived);
        var wireReceived = Interlocked.Read(ref _wireBytesReceived);
        return new ReplicationCompressionSummary(
            ReplicationCompression.CodecName,
            ReplicationCompression.ThresholdBytes,
            Interlocked.Read(ref _requests[(int)ReplicationWireKind.Push]),
            Interlocked.Read(ref _requests[(int)ReplicationWireKind.Pull]),
            Interlocked.Read(ref _requests[(int)ReplicationWireKind.Snapshot]),
            Interlocked.Read(ref _requests[(int)ReplicationWireKind.Blob]),
            uncompressedSent,
            wireSent,
            uncompressedReceived,
            wireReceived,
            Reduction(uncompressedSent, wireSent),
            Reduction(uncompressedReceived, wireReceived))
        {
            BatchPushRequests = Interlocked.Read(ref _batchPushRequests),
            BatchPullRequests = Interlocked.Read(ref _batchPullRequests),
            BatchedPushItems = Interlocked.Read(ref _batchedPushItems),
            BatchedPullItems = Interlocked.Read(ref _batchedPullItems),
        };
    }

    private static double Reduction(long uncompressed, long wire) =>
        uncompressed <= 0 ? 0 : Math.Round(100.0 * (uncompressed - wire) / uncompressed, 2);
}
