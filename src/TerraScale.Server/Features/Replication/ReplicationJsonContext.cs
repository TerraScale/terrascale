using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PeerDescriptor))]
[JsonSerializable(typeof(List<PeerDescriptor>))]
[JsonSerializable(typeof(IReadOnlyList<PeerDescriptor>))]
[JsonSerializable(typeof(PeerSyncState))]
[JsonSerializable(typeof(IReadOnlyList<PeerSyncState>))]
[JsonSerializable(typeof(ReplicationStatusResponse))]
[JsonSerializable(typeof(ReplicationPullResponse))]
[JsonSerializable(typeof(ReplicationPushRequest))]
[JsonSerializable(typeof(ReplicationPushResponse))]
[JsonSerializable(typeof(PeersFileDocument))]
[JsonSerializable(typeof(ReplicationError))]
[JsonSerializable(typeof(ReplicationCompressionSummary))]
[JsonSerializable(typeof(OpLogEntry))]
[JsonSerializable(typeof(IReadOnlyList<OpLogEntry>))]
[JsonSerializable(typeof(OpLogSkip))]
[JsonSerializable(typeof(IReadOnlyList<OpLogSkip>))]
[JsonSerializable(typeof(DatabaseReplicationSummary))]
[JsonSerializable(typeof(IReadOnlyList<DatabaseReplicationSummary>))]
[JsonSerializable(typeof(PeerCursor))]
[JsonSerializable(typeof(IReadOnlyList<PeerCursor>))]
[JsonSerializable(typeof(DocumentSnapshotPayload))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, JsonElement>))]
public sealed partial class ReplicationJsonContext : JsonSerializerContext;
