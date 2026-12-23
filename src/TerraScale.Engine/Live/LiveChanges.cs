using System.Text;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Live;

internal enum LiveChangeKind : byte
{
    Write,
    Delete,
    Other,
}

internal readonly record struct LiveChange(long Seq, LiveChangeKind Kind, string? DocumentId, bool Foreign);

internal sealed record LiveChangeWindow(HashSet<string> Documents, bool Deletes, bool Foreign, bool Opaque);

internal sealed class LiveCollectionChanges
{
    private const int MaxChanges = 256;

    private static readonly LiveChangeWindow Opaque = new([], Deletes: false, Foreign: false, Opaque: true);

    private static readonly string NewestChangesSql =
        $"SELECT seq, kind, doc_id, origin_node FROM _ts_oplog WHERE collection = ?1 AND seq > ?2 ORDER BY seq DESC LIMIT {MaxChanges + 1};";

    private readonly List<LiveChange> _newestFirst;
    private readonly long _completeAfter;
    private LiveChangeWindow? _window;
    private long _windowSince;

    private LiveCollectionChanges(List<LiveChange> newestFirst, long completeAfter)
    {
        _newestFirst = newestFirst;
        _completeAfter = completeAfter;
    }

    public static LiveCollectionChanges Read(LiveRefreshSource source, string collection, long since)
    {
        var opened = RawStatement.Open(source.Db, source.State, NewestChangesSql);
        if (opened is not RawStatement statement)
        {
            return Unreadable();
        }

        using (statement)
        {
            statement.Bind(1, collection);
            statement.Bind(2, since);
            var changes = new List<LiveChange>();
            int rc;
            while ((rc = statement.Step()) == raw.SQLITE_ROW)
            {
                changes.Add(new LiveChange(
                    statement.Int64(0),
                    KindOf(statement.Bytes(1)),
                    statement.IsNull(2) ? null : Encoding.UTF8.GetString(statement.Bytes(2)),
                    !statement.Bytes(3).SequenceEqual(source.NodeId)));
            }

            if (rc != raw.SQLITE_DONE)
            {
                return Unreadable();
            }

            return new LiveCollectionChanges(changes, changes.Count > MaxChanges ? changes[^1].Seq - 1 : since);
        }
    }

    public LiveChangeWindow Since(long seq)
    {
        if (seq < _completeAfter)
        {
            return Opaque;
        }

        if (_window is { } window && _windowSince == seq)
        {
            return window;
        }

        _windowSince = seq;
        return _window = Build(seq);
    }

    private LiveChangeWindow Build(long seq)
    {
        var documents = new HashSet<string>(StringComparer.Ordinal);
        var deletes = false;
        var foreign = false;
        foreach (var change in _newestFirst)
        {
            if (change.Seq <= seq)
            {
                break;
            }

            if (change.Kind == LiveChangeKind.Other || change.DocumentId is not { } id)
            {
                return Opaque;
            }

            documents.Add(id);
            deletes |= change.Kind == LiveChangeKind.Delete;
            foreign |= change.Foreign;
        }

        return new LiveChangeWindow(documents, deletes, foreign, Opaque: false);
    }

    private static LiveCollectionChanges Unreadable() => new([], long.MaxValue);

    private static LiveChangeKind KindOf(ReadOnlySpan<byte> kind)
    {
        if (kind.SequenceEqual("doc_insert"u8) || kind.SequenceEqual("doc_update"u8) || kind.SequenceEqual("doc_upsert"u8))
        {
            return LiveChangeKind.Write;
        }

        return kind.SequenceEqual("doc_delete"u8) ? LiveChangeKind.Delete : LiveChangeKind.Other;
    }
}
