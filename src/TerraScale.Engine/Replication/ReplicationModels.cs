using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Replication;

public static class OpLogKinds
{
    public const string Queue = "queue_change";
    public const string CollectionCreate = "col_create";
    public const string CollectionAddField = "col_add_field";
    public const string CollectionDescriptionSet = "col_description_set";
    public const string CollectionAddRelation = "col_add_relation";
    public const string IndexCreate = "idx_create";
    public const string IndexDrop = "idx_drop";
    public const string CollectionDrop = "col_drop";
    public const string CollectionDropField = "col_drop_field";
    public const string CollectionDropRelation = "col_drop_relation";
    public const string DocumentInsert = "doc_insert";
    public const string DocumentUpdate = "doc_update";
    public const string DocumentUpsert = "doc_upsert";
    public const string DocumentDelete = "doc_delete";
    public const string DatabaseDelete = "db_delete";
    public const string DatabaseDeleteCollection = "ts_databases";
}

public sealed record OpLogEntry(
    long Seq,
    string OpId,
    string OriginNode,
    long Hlc,
    string Kind,
    string Collection,
    string? DocId,
    string Payload,
    string CreatedAt)
{
    public CollectionEpoch? Epoch { get; init; }

    [JsonIgnore]
    public int PayloadByteCount { get; init; }
}

[JsonConverter(typeof(CollectionEpochJsonConverter))]
public readonly record struct CollectionEpoch(long Hlc, string OriginNode)
{
    public static CollectionEpoch None => new(0, string.Empty);

    public static CollectionEpoch Malformed => new(-1, string.Empty);

    public int CompareTo(CollectionEpoch other)
    {
        var byHlc = Hlc.CompareTo(other.Hlc);
        return byHlc != 0 ? byHlc : string.CompareOrdinal(OriginNode, other.OriginNode);
    }

    public string Format() => Hlc == 0 && string.IsNullOrEmpty(OriginNode) ? string.Empty : $"{Hlc.ToString(CultureInfo.InvariantCulture)}:{OriginNode}";

    public static bool TryParse(string? raw, out CollectionEpoch epoch)
    {
        epoch = None;
        if (raw is null)
        {
            return false;
        }

        if (raw.Length == 0)
        {
            return true;
        }

        var separator = raw.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0
            || separator == raw.Length - 1
            || !long.TryParse(raw.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc)
            || hlc <= 0)
        {
            return false;
        }

        epoch = new CollectionEpoch(hlc, raw[(separator + 1)..]);
        return true;
    }
}

public sealed class CollectionEpochJsonConverter : JsonConverter<CollectionEpoch>
{
    public override CollectionEpoch Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return CollectionEpoch.TryParse(reader.GetString(), out var epoch) ? epoch : CollectionEpoch.Malformed;
        }

        reader.Skip();
        return CollectionEpoch.Malformed;
    }

    public override void Write(Utf8JsonWriter writer, CollectionEpoch value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Format());
    }
}

public sealed record CommittedOpBatch(
    string DatabaseKey,
    IReadOnlyList<OpLogEntry> Entries)
{
    public const string CollectionInvalidated = "collection_invalidated";

    public IReadOnlySet<long> SeqsChangingOtherRows { get; init; } = FrozenSet<long>.Empty;

    public long RestoreEpoch { get; init; }
}

public sealed record PeerCursor(
    string PeerNode,
    long LastSeq,
    string UpdatedAt);

public sealed record DatabaseReplicationSummary(
    string DatabaseKey,
    long LastSeq,
    long MaxHlc,
    IReadOnlyList<PeerCursor> PeerCursors)
{
    public long RestoreEpoch { get; init; }

    public IReadOnlyDictionary<string, long>? Origins { get; init; }
}

public sealed record DocumentSnapshotPayload(
    string Id,
    string CreatedAt,
    string UpdatedAt,
    IReadOnlyDictionary<string, JsonElement> Data);

public sealed record CollectionAddFieldPayload(string Collection, FieldDefinition Field);

public sealed record CollectionDescriptionPayload(string Collection, string Description);

public sealed record CollectionAddRelationPayload(string Collection, RelationDefinition Relation);

public sealed record IndexCreatePayload(string Collection, IndexDefinition Index);

public sealed record IndexDropPayload(string Collection, string IndexName);

public sealed record CollectionDropPayload(string Collection);

public sealed record DdlEpochPayload(CollectionEpoch? Epoch, bool? Epoched);

public sealed record CollectionDropFieldPayload(string Collection, string FieldName);

public sealed record CollectionDropRelationPayload(string Collection, string RelationName);

public sealed record DocumentDeletePayload(string Id, IReadOnlyDictionary<string, string>? Refs = null);

public sealed record DatabaseDeletePayload(string DatabaseKey, string? RecordId = null);

public readonly record struct DatabaseTombstone(string DatabaseKey, long Hlc, string OriginNode);

public readonly record struct DatabaseTombstoneMissing(string DatabaseKey);

public readonly union DatabaseTombstoneOutcome(DatabaseTombstone, DatabaseTombstoneMissing, StorageFailure);

public readonly record struct CausalBookmark(string OriginNode, long Seq, long Hlc)
{
    public string Format() => $"{OriginNode}:{Seq}:{Hlc}";

    public static bool TryParse(string? raw, out CausalBookmark bookmark)
    {
        bookmark = default;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var hlcSeparator = raw.LastIndexOf(':');
        if (hlcSeparator <= 0)
        {
            return false;
        }

        var seqSeparator = raw.LastIndexOf(':', hlcSeparator - 1);
        if (seqSeparator <= 0)
        {
            return false;
        }

        var origin = raw[..seqSeparator];
        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        if (!long.TryParse(raw.AsSpan(seqSeparator + 1, hlcSeparator - seqSeparator - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq) || seq < 0)
        {
            return false;
        }

        if (!long.TryParse(raw.AsSpan(hlcSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc) || hlc < 0)
        {
            return false;
        }

        bookmark = new CausalBookmark(origin, seq, hlc);
        return true;
    }
}

public readonly record struct RemoteOpApplied(string OpId, long LocalSeq, long Hlc)
{
    public bool ChangedOtherRows { get; init; }

    internal DeleteUndone? Undone { get; init; }
}

public readonly record struct RemoteOpDuplicate(string OpId);

public readonly record struct RemoteOpSuperseded(string OpId, long LocalSeq, long ExistingHlc, string ExistingOrigin)
{
    public bool ByEarlierDrop { get; init; }

    internal bool DisplacedDocument { get; init; }
}

public readonly record struct RemoteOpDeferred(string OpId, string Reason)
{
    public bool WaitsOnDrop { get; init; }
}

public readonly record struct RemoteOpInvalid(string OpId, string Reason);

public readonly union ApplyRemoteOpOutcome(
    RemoteOpApplied,
    RemoteOpDuplicate,
    RemoteOpSuperseded,
    RemoteOpDeferred,
    RemoteOpInvalid,
    StorageFailure);

public sealed record ApplyRemoteBatchResult(
    int AppliedCount,
    int DuplicateCount,
    int SupersededCount,
    int DeferredCount,
    long LastProcessedSourceSeq,
    IReadOnlyList<OpLogEntry> AppliedEntries)
{
    public ApplyRemoteOpOutcome? LastOutcome { get; init; }

    public int ParkedCount { get; init; }

    public int InvalidCount { get; init; }

    public string? StallReason { get; init; }

    public long CommittedPeerCursor { get; init; }

    public bool OnlyDeleted { get; init; }
}

public sealed record ApplyRemoteBatchPartial(ApplyRemoteBatchResult Applied, StorageFailure Failure);

public readonly union ApplyRemoteBatchOutcome(ApplyRemoteBatchResult, ApplyRemoteBatchPartial, StorageFailure);

public sealed record OpLogSkip(long Seq, string OpId);

public readonly union ReadOpLogSkipsOutcome(IReadOnlyList<OpLogSkip>, StorageFailure);

public enum PeerCursorAdvance
{
    ToLastProcessed,
    WhenContiguous,
}

public readonly union ReadOpLogOutcome(IReadOnlyList<OpLogEntry>, StorageFailure);

public readonly union PeerCursorOutcome(long, StorageFailure);

public readonly union DatabaseSummaryOutcome(DatabaseReplicationSummary, StorageFailure);

public readonly record struct SnapshotExported(string FilePath, long SizeBytes, long LastSeq, long MaxHlc, long RestoreEpoch = 0);

public readonly record struct SnapshotNotFound(string DatabaseKey);

public readonly union ExportSnapshotOutcome(SnapshotExported, SnapshotNotFound, StorageFailure);

public readonly record struct SnapshotImported(string DatabaseKey, long LastSeq, long MaxHlc);

public readonly record struct SnapshotImportRejected(string DatabaseKey, long LocalLastSeq);

public readonly record struct SnapshotOutdated(string DatabaseKey);

public readonly union ImportSnapshotOutcome(SnapshotImported, SnapshotImportRejected, SnapshotOutdated, StorageFailure);

public readonly union CheckWatermarkOutcome(bool, StorageFailure);

public sealed record OpLogBatch(
    string DatabaseKey,
    IReadOnlyList<OpLogEntry> Entries,
    bool HasMore,
    long LastSeq,
    long MaxHlc,
    long OriginMaxHlc,
    long RestoreEpoch)
{
    public long CompactedThrough { get; init; }

    public long QueueCompactedThrough { get; init; }
}

public readonly union PullOpLogBatchOutcome(OpLogBatch, StorageFailure);

public sealed record DeferredOpInfo(
    string OpId,
    string OriginNode,
    long Hlc,
    string Kind,
    string Collection,
    string? DocId,
    int Attempts,
    string Reason,
    string FirstDeferredAt,
    string LastAttemptAt,
    string NextAttemptAt,
    string WaitsOn,
    string Payload);

public readonly union ListDeferredOpsOutcome(IReadOnlyList<DeferredOpInfo>, StorageFailure);
