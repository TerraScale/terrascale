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
    public IReadOnlyList<ReplicationTransfer> Transfers { get; init; } = [];

    public int PushThresholdBytes => ReplicationCompression.PushThresholdBytes;

    public long StreamPushes { get; init; }

    public long BinaryAcknowledgements { get; init; }

    public long DeltaBytesSaved { get; init; }

    public long BatchPushRequests { get; init; }

    public long BatchPullRequests { get; init; }

    public long BatchedPushItems { get; init; }

    public long BatchedPullItems { get; init; }
}

public sealed record ReplicationTransfer(string Kind, long Requests, long RawBytes, long WireBytes);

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
    private readonly long[] _rawByKind = new long[Enum.GetValues<ReplicationWireKind>().Length];
    private readonly long[] _wireByKind = new long[Enum.GetValues<ReplicationWireKind>().Length];
    private long _uncompressedBytesReceived;
    private long _wireBytesReceived;
    private long _deltaBytesSaved;
    private long _streamPushes;
    private long _binaryAcknowledgements;
    private long _batchPushRequests;

    public void RecordDelta(long savings) => Interlocked.Add(ref _deltaBytesSaved, savings);
    private long _batchPullRequests;
    private long _batchedPushItems;
    private long _batchedPullItems;

    public void RecordSent(ReplicationWireKind kind, long uncompressedBytes, long wireBytes)
    {
        Interlocked.Increment(ref _requests[(int)kind]);
        Interlocked.Add(ref _rawByKind[(int)kind], uncompressedBytes);
        Interlocked.Add(ref _wireByKind[(int)kind], wireBytes);
    }

    public void RecordReceived(long uncompressedBytes, long wireBytes)
    {
        Interlocked.Add(ref _uncompressedBytesReceived, uncompressedBytes);
        Interlocked.Add(ref _wireBytesReceived, wireBytes);
    }

    internal void RecordStreamPush() => Interlocked.Increment(ref _streamPushes);

    internal void RecordBinaryAcknowledgement() => Interlocked.Increment(ref _binaryAcknowledgements);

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
        var transfers = new ReplicationTransfer[_requests.Length];
        long uncompressedSent = 0;
        long wireSent = 0;
        for (var i = 0; i < transfers.Length; i++)
        {
            var raw = Interlocked.Read(ref _rawByKind[i]);
            var wire = Interlocked.Read(ref _wireByKind[i]);
            transfers[i] = new ReplicationTransfer(((ReplicationWireKind)i).ToString(), Interlocked.Read(ref _requests[i]), raw, wire);
            uncompressedSent += raw;
            wireSent += wire;
        }

        var uncompressedReceived = Interlocked.Read(ref _uncompressedBytesReceived);
        var wireReceived = Interlocked.Read(ref _wireBytesReceived);
        return new ReplicationCompressionSummary(
            ReplicationCompression.CodecName,
            ReplicationCompression.ThresholdBytes,
            transfers[(int)ReplicationWireKind.Push].Requests,
            transfers[(int)ReplicationWireKind.Pull].Requests,
            transfers[(int)ReplicationWireKind.Snapshot].Requests,
            transfers[(int)ReplicationWireKind.Blob].Requests,
            uncompressedSent,
            wireSent,
            uncompressedReceived,
            wireReceived,
            Reduction(uncompressedSent, wireSent),
            Reduction(uncompressedReceived, wireReceived))
        {
            Transfers = transfers,
            StreamPushes = Interlocked.Read(ref _streamPushes),
            BinaryAcknowledgements = Interlocked.Read(ref _binaryAcknowledgements),
            DeltaBytesSaved = Interlocked.Read(ref _deltaBytesSaved),
            BatchPushRequests = Interlocked.Read(ref _batchPushRequests),
            BatchPullRequests = Interlocked.Read(ref _batchPullRequests),
            BatchedPushItems = Interlocked.Read(ref _batchedPushItems),
            BatchedPullItems = Interlocked.Read(ref _batchedPullItems),
        };
    }

    private static double Reduction(long uncompressed, long wire) =>
        uncompressed <= 0 ? 0 : Math.Round(100.0 * (uncompressed - wire) / uncompressed, 2);
}
