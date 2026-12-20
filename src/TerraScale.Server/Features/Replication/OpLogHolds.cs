using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public readonly record struct OpLogHoldsFlushed(int Written, int Forgotten);

public readonly record struct OpLogHoldsFlushFailed(string Detail);

public readonly union OpLogHoldsFlushOutcome(OpLogHoldsFlushed, OpLogHoldsFlushFailed);

public sealed record OpLogHoldView(string PeerNode, long Seq, long RestoreEpoch, DateTimeOffset ReportedAt, bool Stale);

public sealed record OpLogHoldResolution(IReadOnlyList<OpLogPeerHold> Holds, IReadOnlyList<OpLogHoldView> Stale);

public sealed class OpLogHolds
{
    public const string FileName = "oplog-holds.db";

    public static readonly TimeSpan PersistRefresh = TimeSpan.FromMinutes(5);

    private const string SchemaSql = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS holds (
            db_key TEXT NOT NULL,
            peer_node TEXT NOT NULL,
            seq INTEGER NOT NULL,
            restore_epoch INTEGER NOT NULL,
            reported_at TEXT NOT NULL,
            PRIMARY KEY (db_key, peer_node)
        ) STRICT, WITHOUT ROWID;
        """;

    private const string UpsertSql = """
        INSERT INTO holds (db_key, peer_node, seq, restore_epoch, reported_at) VALUES (@db, @peer, @seq, @epoch, @at)
        ON CONFLICT(db_key, peer_node) DO UPDATE SET seq = excluded.seq, restore_epoch = excluded.restore_epoch, reported_at = excluded.reported_at;
        """;

    private readonly record struct Hold(long Seq, long RestoreEpoch, DateTimeOffset ReportedAt);

    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAt;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<string, Hold>> _holds = new(StringComparer.Ordinal);
    private readonly HashSet<(string DatabaseKey, string PeerNode)> _dirty = [];
    private readonly Dictionary<(string DatabaseKey, string PeerNode), DateTimeOffset> _persisted = [];
    private readonly HashSet<string> _forgotten = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forgottenPeers = new(StringComparer.Ordinal);

    public OpLogHolds(string stateDirectory, TimeProvider timeProvider)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, FileName);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString();
        _timeProvider = timeProvider;
        _startedAt = timeProvider.GetUtcNow();
        LoadDetail = Load(path);
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var schema = connection.CreateCommand();
        schema.CommandText = SchemaSql;
        schema.ExecuteNonQuery();
    }

    public string? LoadDetail { get; }

    public event Action<string>? Advanced;

    public void Report(string databaseKey, string peerNode, long seq, long restoreEpoch)
    {
        if (peerNode.Length == 0 || seq < 0)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        bool advanced;
        lock (_lock)
        {
            if (!_holds.TryGetValue(databaseKey, out var peers))
            {
                peers = new Dictionary<string, Hold>(StringComparer.Ordinal);
                _holds[databaseKey] = peers;
            }

            if (peers.TryGetValue(peerNode, out var previous) && restoreEpoch < previous.RestoreEpoch)
            {
                return;
            }

            advanced = previous.ReportedAt == default || previous.Seq != seq || previous.RestoreEpoch != restoreEpoch;
            peers[peerNode] = new Hold(seq, restoreEpoch, now);
            if (advanced || !_persisted.TryGetValue((databaseKey, peerNode), out var persistedAt) || now - persistedAt >= PersistRefresh)
            {
                _dirty.Add((databaseKey, peerNode));
            }
        }

        if (advanced)
        {
            Advanced?.Invoke(databaseKey);
        }
    }

    public void Forget(string databaseKey)
    {
        lock (_lock)
        {
            if (_holds.Remove(databaseKey))
            {
                _dirty.RemoveWhere(d => string.Equals(d.DatabaseKey, databaseKey, StringComparison.Ordinal));
            }

            foreach (var key in _persisted.Keys.Where(k => string.Equals(k.DatabaseKey, databaseKey, StringComparison.Ordinal)).ToList())
            {
                _persisted.Remove(key);
            }

            _forgotten.Add(databaseKey);
        }
    }

    public void ForgetPeer(string peerNode)
    {
        lock (_lock)
        {
            foreach (var peers in _holds.Values)
            {
                peers.Remove(peerNode);
            }

            _dirty.RemoveWhere(d => string.Equals(d.PeerNode, peerNode, StringComparison.Ordinal));
            foreach (var key in _persisted.Keys.Where(k => string.Equals(k.PeerNode, peerNode, StringComparison.Ordinal)).ToList())
            {
                _persisted.Remove(key);
            }

            _forgottenPeers.Add(peerNode);
        }
    }

    public OpLogHoldResolution Resolve(string databaseKey, IReadOnlyList<string> peers, long restoreEpoch, TimeSpan bound)
    {
        var now = _timeProvider.GetUtcNow();
        var holds = new List<OpLogPeerHold>(peers.Count);
        List<OpLogHoldView>? stale = null;
        lock (_lock)
        {
            if (!_holds.TryGetValue(databaseKey, out var known))
            {
                known = new Dictionary<string, Hold>(StringComparer.Ordinal);
                _holds[databaseKey] = known;
            }

            for (var i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                if (!known.TryGetValue(peer, out var hold))
                {
                    hold = new Hold(0, restoreEpoch, now);
                    known[peer] = hold;
                    _dirty.Add((databaseKey, peer));
                }

                var seq = hold.RestoreEpoch == restoreEpoch ? hold.Seq : 0;
                var heard = hold.ReportedAt > _startedAt ? hold.ReportedAt : _startedAt;
                if (now - heard > bound)
                {
                    (stale ??= []).Add(new OpLogHoldView(peer, seq, hold.RestoreEpoch, hold.ReportedAt, Stale: true));
                    continue;
                }

                holds.Add(new OpLogPeerHold(peer, seq));
            }
        }

        return new OpLogHoldResolution(holds, stale ?? []);
    }

    public IReadOnlyList<OpLogHoldView> Describe(string databaseKey, long restoreEpoch, TimeSpan bound)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (!_holds.TryGetValue(databaseKey, out var known))
            {
                return [];
            }

            var views = new List<OpLogHoldView>(known.Count);
            foreach (var (peer, hold) in known)
            {
                var heard = hold.ReportedAt > _startedAt ? hold.ReportedAt : _startedAt;
                views.Add(new OpLogHoldView(peer, hold.RestoreEpoch == restoreEpoch ? hold.Seq : 0, hold.RestoreEpoch, hold.ReportedAt, now - heard > bound));
            }

            return views;
        }
    }

    public async ValueTask<OpLogHoldsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        List<(string DatabaseKey, string PeerNode, Hold Hold)> rows;
        List<string> forgotten;
        List<string> forgottenPeers;
        lock (_lock)
        {
            rows = new List<(string, string, Hold)>(_dirty.Count);
            foreach (var (databaseKey, peerNode) in _dirty)
            {
                if (_holds.TryGetValue(databaseKey, out var peers) && peers.TryGetValue(peerNode, out var hold))
                {
                    rows.Add((databaseKey, peerNode, hold));
                }
            }

            forgotten = [.. _forgotten];
            forgottenPeers = [.. _forgottenPeers];
            _dirty.Clear();
            _forgotten.Clear();
            _forgottenPeers.Clear();
        }

        if (rows.Count == 0 && forgotten.Count == 0 && forgottenPeers.Count == 0)
        {
            return new OpLogHoldsFlushed(0, 0);
        }

        var committed = false;
        try
        {
            var written = await WriteAsync(rows, forgotten, forgottenPeers, cancellationToken).ConfigureAwait(false);
            committed = written switch
            {
                OpLogHoldsFlushed => true,
                OpLogHoldsFlushFailed => false,
            };
            if (committed)
            {
                NotePersisted(rows);
            }

            return written;
        }
        finally
        {
            if (!committed)
            {
                Requeue(rows, forgotten, forgottenPeers);
            }
        }
    }

    private void NotePersisted(List<(string DatabaseKey, string PeerNode, Hold Hold)> rows)
    {
        lock (_lock)
        {
            foreach (var row in rows)
            {
                if (_holds.ContainsKey(row.DatabaseKey))
                {
                    _persisted[(row.DatabaseKey, row.PeerNode)] = row.Hold.ReportedAt;
                }
            }
        }
    }

    private void Requeue(List<(string DatabaseKey, string PeerNode, Hold Hold)> rows, List<string> forgotten, List<string> forgottenPeers)
    {
        lock (_lock)
        {
            foreach (var row in rows)
            {
                if (_holds.ContainsKey(row.DatabaseKey))
                {
                    _dirty.Add((row.DatabaseKey, row.PeerNode));
                }
            }

            _forgotten.UnionWith(forgotten);
            _forgottenPeers.UnionWith(forgottenPeers);
        }
    }

    private async ValueTask<OpLogHoldsFlushOutcome> WriteAsync(
        List<(string DatabaseKey, string PeerNode, Hold Hold)> rows,
        List<string> forgotten,
        List<string> forgottenPeers,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var databaseKey in forgotten)
            {
                await using var delete = connection.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM holds WHERE db_key = @db;";
                delete.Parameters.AddWithValue("@db", databaseKey);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var peerNode in forgottenPeers)
            {
                await using var delete = connection.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM holds WHERE peer_node = @peer;";
                delete.Parameters.AddWithValue("@peer", peerNode);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var upsert = connection.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = UpsertSql;
            var db = upsert.Parameters.Add("@db", SqliteType.Text);
            var peer = upsert.Parameters.Add("@peer", SqliteType.Text);
            var seq = upsert.Parameters.Add("@seq", SqliteType.Integer);
            var epoch = upsert.Parameters.Add("@epoch", SqliteType.Integer);
            var at = upsert.Parameters.Add("@at", SqliteType.Text);
            foreach (var row in rows)
            {
                db.Value = row.DatabaseKey;
                peer.Value = row.PeerNode;
                seq.Value = row.Hold.Seq;
                epoch.Value = row.Hold.RestoreEpoch;
                at.Value = row.Hold.ReportedAt.ToString("O", CultureInfo.InvariantCulture);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new OpLogHoldsFlushed(rows.Count, forgotten.Count + forgottenPeers.Count);
        }
        catch (SqliteException ex)
        {
            return new OpLogHoldsFlushFailed(ex.Message);
        }
    }

    private string? Load(string path)
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            EnsureSchema(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT db_key, peer_node, seq, restore_epoch, reported_at FROM holds;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var reportedAt))
                {
                    continue;
                }

                var databaseKey = reader.GetString(0);
                if (!_holds.TryGetValue(databaseKey, out var peers))
                {
                    peers = new Dictionary<string, Hold>(StringComparer.Ordinal);
                    _holds[databaseKey] = peers;
                }

                var peerNode = reader.GetString(1);
                peers[peerNode] = new Hold(reader.GetInt64(2), reader.GetInt64(3), reportedAt);
                _persisted[(databaseKey, peerNode)] = reportedAt;
            }

            return null;
        }
        catch (SqliteException ex)
        {
            _holds.Clear();
            _persisted.Clear();
            SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
            return Recreate(ex.Message);
        }
    }

    private string Recreate(string detail)
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            EnsureSchema(connection);
            return detail;
        }
        catch (SqliteException ex)
        {
            return $"{detail}; recreating it failed too: {ex.Message}";
        }
    }
}
