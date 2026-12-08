using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct ChangeIndexFailure(string Detail);

public readonly union ChangeIndexPageOutcome(ChangeIndexPage, ChangeIndexFailure);

public sealed partial class ReplicationChangeIndex
{
    public const string FileName = "change-index.db";

    public const string FenceFileName = "change-index.fence";

    private const string SchemaSql = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS index_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT, WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS index_rows (
            db_key TEXT PRIMARY KEY,
            gen INTEGER NOT NULL,
            last_seq INTEGER NOT NULL,
            max_hlc INTEGER NOT NULL,
            restore_epoch INTEGER NOT NULL,
            cold INTEGER NOT NULL,
            held INTEGER NOT NULL,
            cursors TEXT,
            behind TEXT,
            origins TEXT,
            origins_gen INTEGER
        ) STRICT, WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_index_rows_gen ON index_rows(gen);
        CREATE TABLE IF NOT EXISTS index_peers (
            node TEXT PRIMARY KEY,
            region TEXT NOT NULL,
            url TEXT NOT NULL,
            incarnation TEXT NOT NULL,
            mark INTEGER NOT NULL,
            departed_ms INTEGER
        ) STRICT, WITHOUT ROWID;
        """;

    private const string OriginsColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('index_rows') WHERE name = 'origins';";

    private const string AddOriginsColumnsSql = "ALTER TABLE index_rows ADD COLUMN origins TEXT; ALTER TABLE index_rows ADD COLUMN origins_gen INTEGER;";

    private const string ConnectionPragmas = "PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";

    private readonly string _path;
    private readonly string _fencePath;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private long _generation;
    private long _durableGeneration;

    public ReplicationChangeIndex(string stateDirectory, string tempDirectory, ILogger logger)
    {
        _logger = logger;
        Directory.CreateDirectory(stateDirectory);
        _path = Path.Combine(stateDirectory, FileName);
        _fencePath = Path.Combine(tempDirectory, FenceFileName);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString();
        var fence = ReadAndDeleteFence();
        if (!TryLoad(fence))
        {
            Discard();
            if (!TryLoad(fence))
            {
                throw new InvalidOperationException($"The replication change index at '{_path}' cannot be created.");
            }
        }
    }

    public async ValueTask<ChangeIndexPageOutcome> ReadPageAsync(string node, long since, int limit, CancellationToken cancellationToken)
    {
        var durable = DurableGeneration;
        if (since >= durable)
        {
            return new ChangeIndexPage(node, Incarnation, durable, [], false) { Ready = Ready };
        }

        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT db_key, gen, last_seq, max_hlc, restore_epoch, cold, origins, origins_gen FROM index_rows WHERE gen > @since AND held = 1 ORDER BY gen LIMIT @limit;";
            command.Parameters.AddWithValue("@since", since);
            command.Parameters.AddWithValue("@limit", limit + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<ChangeIndexRow>(Math.Min(limit, 256));
            var more = false;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (rows.Count == limit)
                {
                    more = true;
                    break;
                }

                rows.Add(new ChangeIndexRow(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5) != 0)
                {
                    Origins = ReadOrigins(reader, 6, 7, reader.GetInt64(1)),
                });
            }

            return new ChangeIndexPage(node, Incarnation, durable, rows, more) { Ready = Ready };
        }
        catch (SqliteException ex)
        {
            return new ChangeIndexFailure(ex.Message);
        }
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await FlushLockedAsync();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            Volatile.Write(ref _closed, 1);
            if (await FlushLockedAsync() && _dirty.IsEmpty && Ready && Volatile.Read(ref _fenceHeld) == 0)
            {
                WriteFence();
                if (Volatile.Read(ref _closed) != 1 || !_dirty.IsEmpty)
                {
                    DeleteFence();
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose() => _writeGate.Dispose();

    private async ValueTask<bool> FlushLockedAsync()
    {
        var cancellationToken = CancellationToken.None;
        var batch = new List<(Entry Entry, FlushedRow Row)>();
        while (_dirty.TryDequeue(out var entry))
        {
            Volatile.Write(ref entry.Dirty, 0);
            lock (entry.Gate)
            {
                batch.Add((entry, new FlushedRow(entry.ToRow(), entry.Held, entry.Behind, Drop(entry))));
            }
        }

        List<ChangeIndexPeer?> peers;
        List<string> peerNodes;
        lock (_stateLock)
        {
            peerNodes = [.. _dirtyPeers];
            peers = peerNodes.ConvertAll(node => _peers.TryGetValue(node, out var peer) ? peer : null);
            _dirtyPeers.Clear();
        }

        if (batch.Count == 0 && peerNodes.Count == 0)
        {
            return true;
        }

        var generation = _generation;
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (_, flushed) in batch)
            {
                var row = flushed.Row;
                if (flushed.Drop)
                {
                    await ExecuteAsync(connection, transaction, "DELETE FROM index_rows WHERE db_key = @k;", cancellationToken, ("@k", row.DatabaseKey));
                    continue;
                }

                generation++;
                await ExecuteAsync(
                    connection,
                    transaction,
                    """
                    INSERT INTO index_rows (db_key, gen, last_seq, max_hlc, restore_epoch, cold, held, cursors, behind, origins, origins_gen) VALUES (@k, @g, @s, @h, @e, @c, @d, @u, @b, @o, @g)
                    ON CONFLICT(db_key) DO UPDATE SET gen = excluded.gen, last_seq = excluded.last_seq, max_hlc = excluded.max_hlc,
                        restore_epoch = excluded.restore_epoch, cold = excluded.cold, held = excluded.held, cursors = excluded.cursors, behind = excluded.behind,
                        origins = excluded.origins, origins_gen = excluded.origins_gen;
                    """,
                    cancellationToken,
                    ("@k", row.DatabaseKey),
                    ("@g", generation),
                    ("@s", row.LastSeq),
                    ("@h", row.MaxHlc),
                    ("@e", row.RestoreEpoch),
                    ("@c", row.Cold ? 1L : 0L),
                    ("@d", flushed.Held ? 1L : 0L),
                    ("@u", row.Cursors is { } cursors ? JsonSerializer.Serialize(cursors, ServerJson.Options) : null),
                    ("@b", flushed.Behind.Length > 0 ? JsonSerializer.Serialize(flushed.Behind, ServerJson.Options) : null),
                    ("@o", row.Origins is { } origins ? JsonSerializer.Serialize(origins, ServerJson.Options) : null));
            }

            for (var i = 0; i < peerNodes.Count; i++)
            {
                if (peers[i] is { } peer)
                {
                    await ExecuteAsync(
                        connection,
                        transaction,
                        "INSERT OR REPLACE INTO index_peers (node, region, url, incarnation, mark, departed_ms) VALUES (@n, @r, @u, @i, @m, @d);",
                        cancellationToken,
                        ("@n", peer.Node),
                        ("@r", peer.Region),
                        ("@u", peer.Url),
                        ("@i", peer.Incarnation),
                        ("@m", peer.Mark),
                        ("@d", peer.DepartedAt?.ToUnixTimeMilliseconds()));
                }
                else
                {
                    await ExecuteAsync(connection, transaction, "DELETE FROM index_peers WHERE node = @n;", cancellationToken, ("@n", peerNodes[i]));
                }
            }

            await ExecuteAsync(connection, transaction, "INSERT OR REPLACE INTO index_meta (key, value) VALUES ('generation', @g);", cancellationToken, ("@g", generation.ToString(CultureInfo.InvariantCulture)));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            LogFlushFailed(_logger, ex.Message);
            Requeue(batch, peerNodes);
            return false;
        }

        generation = _generation;
        foreach (var (entry, flushed) in batch)
        {
            lock (entry.Gate)
            {
                if (flushed.Drop)
                {
                    if (Drop(entry) && Volatile.Read(ref entry.Dirty) == 0)
                    {
                        _rows.TryRemove(new KeyValuePair<string, Entry>(entry.Key, entry));
                    }

                    continue;
                }

                generation++;
                entry.Generation = generation;
            }
        }

        _generation = generation;
        Interlocked.Exchange(ref _durableGeneration, generation);
        return true;
    }

    private static bool Drop(Entry entry) => entry.Removed || (!entry.Held && entry.Behind.Length == 0);

    private void Requeue(List<(Entry Entry, FlushedRow Row)> batch, List<string> peerNodes)
    {
        foreach (var (entry, _) in batch)
        {
            MarkDirty(entry);
        }

        lock (_stateLock)
        {
            foreach (var node in peerNodes)
            {
                _dirtyPeers.Add(node);
            }
        }
    }

    private bool TryLoad(string? fence)
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            Execute(connection, ConnectionPragmas);
            Execute(connection, SchemaSql);
            if (Convert.ToInt64(Scalar(connection, OriginsColumnCountSql), CultureInfo.InvariantCulture) == 0)
            {
                Execute(connection, AddOriginsColumnsSql);
            }

            var incarnation = ReadMeta(connection, "incarnation");
            if (incarnation is null)
            {
                incarnation = Guid.NewGuid().ToString("N");
                Execute(connection, "INSERT OR REPLACE INTO index_meta (key, value) VALUES ('incarnation', @v);", ("@v", incarnation));
            }

            var generation = long.TryParse(ReadMeta(connection, "generation"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            LoadRows(connection);
            LoadPeers(connection);
            Incarnation = incarnation;
            _generation = generation;
            _durableGeneration = generation;
            NeedsRecovery = !string.Equals(fence, incarnation, StringComparison.Ordinal);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException or InvalidCastException)
        {
            LogLoadFailed(_logger, _path, ex.Message);
            _rows.Clear();
            _behindKeys.Clear();
            _behindPerNode.Clear();
            lock (_stateLock)
            {
                _peers.Clear();
            }

            return false;
        }
    }

    private void LoadRows(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT db_key, gen, last_seq, max_hlc, restore_epoch, cold, held, cursors, behind, origins, origins_gen FROM index_rows;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var entry = new Entry(reader.GetString(0))
            {
                Generation = reader.GetInt64(1),
                LastSeq = reader.GetInt64(2),
                MaxHlc = reader.GetInt64(3),
                RestoreEpoch = reader.GetInt64(4),
                Cold = reader.GetInt64(5) != 0,
                Held = reader.GetInt64(6) != 0,
                Cursors = reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<Dictionary<string, long>>(reader.GetString(7), ServerJson.Options),
                Origins = ReadOrigins(reader, 9, 10, reader.GetInt64(1)),
            };
            _rows[entry.Key] = entry;
            if (!reader.IsDBNull(8) && JsonSerializer.Deserialize<string[]>(reader.GetString(8), ServerJson.Options) is { Length: > 0 } behind)
            {
                lock (entry.Gate)
                {
                    SetBehindLocked(entry, behind);
                }
            }
        }
    }

    private void LoadPeers(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT node, region, url, incarnation, mark, departed_ms FROM index_peers;";
        using var reader = command.ExecuteReader();
        lock (_stateLock)
        {
            while (reader.Read())
            {
                var departed = reader.IsDBNull(5) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
                _peers[reader.GetString(0)] = new ChangeIndexPeer(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), departed);
            }
        }
    }

    private void Discard()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in (string[])["", "-wal", "-shm"])
        {
            try
            {
                File.Delete(_path + suffix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogLoadFailed(_logger, _path + suffix, ex.Message);
            }
        }
    }

    private string? ReadAndDeleteFence()
    {
        try
        {
            if (!File.Exists(_fencePath))
            {
                return null;
            }

            var content = File.ReadAllText(_fencePath).Trim();
            File.Delete(_fencePath);
            return content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLoadFailed(_logger, _fencePath, ex.Message);
            return null;
        }
    }

    private void DeleteFence()
    {
        try
        {
            File.Delete(_fencePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLoadFailed(_logger, _fencePath, ex.Message);
        }
    }

    private void WriteFence()
    {
        try
        {
            using var stream = new FileStream(_fencePath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Incarnation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLoadFailed(_logger, _fencePath, ex.Message);
        }
    }

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = ConnectionPragmas;
            await pragma.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async ValueTask ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    private static Dictionary<string, long>? ReadOrigins(SqliteDataReader reader, int originsOrdinal, int generationOrdinal, long generation) =>
        reader.IsDBNull(originsOrdinal) || reader.IsDBNull(generationOrdinal) || reader.GetInt64(generationOrdinal) != generation
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, long>>(reader.GetString(originsOrdinal), ServerJson.Options);

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static string? ReadMeta(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM index_meta WHERE key = @k;";
        command.Parameters.AddWithValue("@k", key);
        return command.ExecuteScalar() as string;
    }

    private readonly record struct FlushedRow(ChangeIndexRow Row, bool Held, string[] Behind, bool Drop);

    [LoggerMessage(EventId = 7135, Level = LogLevel.Warning, Message = "Replication change index at {Path} could not be loaded and is rebuilt: {Detail}")]
    private static partial void LogLoadFailed(ILogger logger, string path, string detail);

    [LoggerMessage(EventId = 7136, Level = LogLevel.Warning, Message = "Replication change index flush failed; retrying on the next tick: {Detail}")]
    private static partial void LogFlushFailed(ILogger logger, string detail);
}
