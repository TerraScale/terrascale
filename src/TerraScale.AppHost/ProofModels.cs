using System.Text.Json.Serialization;

namespace TerraScale.AppHost;

internal sealed record DirectionalPath(
    string From,
    string To,
    double OneWayEmulatedMs,
    LatencySummary PushArrival,
    LatencySummary BookmarkRead,
    int BookmarkReadsExact,
    int BookmarkReads);

internal sealed record DirectionalReport(int WritesPerOrigin, LatencySummary WriteAck, IReadOnlyList<DirectionalPath> Paths);

internal sealed record StormReport(
    int Writes,
    int Succeeded,
    double ElapsedMs,
    double WritesPerSecond,
    LatencySummary WriteAck,
    double ConvergenceMs,
    IReadOnlyList<NodeState> Nodes,
    bool Identical);

internal sealed record NodeState(string Node, int Count, string Sha256);

internal sealed record ConflictReport(
    int Rounds,
    double ConvergenceMs,
    string WinnerTitle,
    string WinnerBody,
    string WinnerUpdatedAt,
    bool WinnerFromFinalRound,
    bool Stable);

internal sealed record OutageReport(
    string StoppedNode,
    double StopMs,
    int MutationsWhileDown,
    int BulkDocuments,
    double RestartReadyMs,
    double CatchUpMs,
    bool SnapshotBootstrapped,
    long BootstrapCursor,
    long SnapshotsStreamedDelta,
    long BlobsStreamedDelta,
    bool CompressibleBlobZstd,
    bool IncompressibleBlobRaw,
    bool BlobsExact,
    IReadOnlyList<NodeState> Ledger);

internal sealed record SnapshotWireReport(
    string DatabaseKey,
    long RawBytes,
    long WireBytes,
    double CompressionRatio,
    double SavingsPercent,
    double DownloadMs,
    double DecompressMs,
    string ContentEncoding,
    bool SqliteHeader,
    long LegacyRawBytes,
    bool LegacySqliteHeader);

internal sealed record CodecResult(
    string Payload,
    string Codec,
    long RawBytes,
    long CompressedBytes,
    double SavingsPercent,
    double CompressMs,
    double CompressMBps,
    double DecompressMs,
    double DecompressMBps,
    double RoundTripMs,
    bool Verified);

internal sealed record NodeWireTelemetry(
    string Node,
    string Codec,
    long PushRequests,
    long PullRequests,
    long SnapshotsStreamed,
    long BlobsStreamed,
    long UncompressedBytesSent,
    long WireBytesSent,
    long UncompressedBytesReceived,
    long WireBytesReceived,
    double SentReductionPercent,
    double ReceivedReductionPercent);

internal sealed record ClusterWireTelemetry(
    string Phase,
    IReadOnlyList<NodeWireTelemetry> Nodes,
    long UncompressedBytesSent,
    long WireBytesSent,
    long UncompressedBytesReceived,
    long WireBytesReceived,
    double SentReductionPercent,
    double ReceivedReductionPercent);

internal sealed record ProofReport(
    string Mode,
    string StartedAt,
    double TotalSeconds,
    IReadOnlyList<string> Nodes,
    DirectionalReport? Directional,
    StormReport? Storm,
    ConflictReport? Conflict,
    OutageReport? Outage,
    SnapshotWireReport? Snapshot,
    IReadOnlyList<CodecResult> Codecs,
    ClusterWireTelemetry? Telemetry,
    ClusterWireTelemetry? TelemetryAfterCatchUp,
    IReadOnlyList<WanRouteStats> Wan,
    IReadOnlyList<CheckResult> Checks,
    bool Passed);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProofReport))]
internal sealed partial class ProofJsonContext : JsonSerializerContext;
