using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Replication;

public readonly record struct UnfinishedRecorded(string DatabaseKey);

public readonly record struct UnfinishedWriteFailed(string Detail);

public readonly union UnfinishedWriteOutcome(UnfinishedRecorded, UnfinishedWriteFailed);

public readonly record struct LedgerOpened(string LedgerPath);

public readonly record struct LedgerCreated(string LedgerPath);

public readonly record struct LedgerLost(string LedgerPath);

public readonly record struct LedgerSetAside(string LedgerPath, string CorruptPath, string Detail);

public readonly record struct LedgerUnusable(string LedgerPath, string Detail);

public readonly union LedgerStart(LedgerOpened, LedgerCreated, LedgerLost, LedgerSetAside, LedgerUnusable);

public sealed class UnfinishedCopies
{
    public const string FileName = "unfinished-copies.db";

    public const string FormatFileName = "unfinished-copies.format";

    public const string UnknownRecord = "";

    private const string RecoveryKey = "";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS unfinished (db_key TEXT PRIMARY KEY, record_id TEXT NOT NULL) STRICT, WITHOUT ROWID;
        """;

    private const string ConnectionPragmas = "PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";

    private readonly ConcurrentDictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly Lock _writeLock = new();
    private readonly string _connectionString;
    private int _count;

    public UnfinishedCopies(string stateDirectory, DateTimeOffset now)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, FileName);
        var formatPath = Path.Combine(stateDirectory, FormatFileName);
        var existed = File.Exists(path);
        var formatKnown = File.Exists(formatPath);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString();
        var failure = Load(formatKnown, out var recovering);
        Start = failure is null
            ? recovering ? new LedgerLost(path) : existed ? new LedgerOpened(path) : new LedgerCreated(path)
            : formatKnown ? SetAside(path, $"{path}.corrupt-{now.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}", failure) : new LedgerUnusable(path, failure);
        if (!formatKnown && Start is not LedgerUnusable)
        {
            FormatWriteFailure = WriteFormat(formatPath);
        }
    }

    public LedgerStart Start { get; }

    public string? FormatWriteFailure { get; }

    public int Count => Volatile.Read(ref _count);

    public bool Contains(string databaseKey) => Volatile.Read(ref _count) > 0 && _keys.ContainsKey(databaseKey);

    public string? RecordOf(string databaseKey) => _keys.TryGetValue(databaseKey, out var recordId) ? recordId : null;

    public IReadOnlyList<string> Keys() => [.. _keys.Keys];

    public UnfinishedWriteOutcome Mark(string databaseKey, string recordId)
    {
        lock (_writeLock)
        {
            var written = Write("INSERT OR REPLACE INTO unfinished (db_key, record_id) VALUES (@key, @record);", databaseKey, recordId);
            if (Succeeded(written))
            {
                _keys[databaseKey] = recordId;
                Volatile.Write(ref _count, _keys.Count);
            }

            return written;
        }
    }

    public UnfinishedWriteOutcome Clear(string databaseKey)
    {
        lock (_writeLock)
        {
            if (!_keys.ContainsKey(databaseKey))
            {
                return new UnfinishedRecorded(databaseKey);
            }

            var written = Write("DELETE FROM unfinished WHERE db_key = @key;", databaseKey, null);
            if (Succeeded(written))
            {
                _keys.TryRemove(databaseKey, out _);
                Volatile.Write(ref _count, _keys.Count);
            }

            return written;
        }
    }

    internal UnfinishedWriteOutcome CompleteRecovery() =>
        Write("DELETE FROM unfinished WHERE db_key = @key;", RecoveryKey, null);

    private string? Load(bool formatKnown, out bool recovering)
    {
        recovering = false;
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using (var setup = connection.CreateCommand())
            {
                setup.CommandText = ConnectionPragmas + "PRAGMA journal_mode = WAL;";
                setup.ExecuteNonQuery();
                using var transaction = connection.BeginTransaction();
                setup.Transaction = transaction;
                setup.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'unfinished');";
                var replacing = formatKnown && setup.ExecuteScalar() is 0L;
                setup.CommandText = SchemaSql;
                setup.ExecuteNonQuery();
                if (replacing)
                {
                    setup.CommandText = "INSERT INTO unfinished (db_key, record_id) VALUES (@key, @record);";
                    setup.Parameters.AddWithValue("@key", RecoveryKey);
                    setup.Parameters.AddWithValue("@record", UnknownRecord);
                    setup.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT db_key, record_id FROM unfinished;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                if (key == RecoveryKey)
                {
                    recovering = true;
                    continue;
                }

                _keys[key] = reader.GetString(1);
            }

            _count = _keys.Count;
            return null;
        }
        catch (SqliteException ex)
        {
            _keys.Clear();
            _count = 0;
            return ex.Message.TrimEnd('.');
        }
    }

    private LedgerStart SetAside(string path, string corruptPath, string detail)
    {
        using (var pooled = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(pooled);
        }

        try
        {
            File.Move(path, corruptPath);
            foreach (var suffix in (ReadOnlySpan<string>)["-wal", "-shm"])
            {
                if (File.Exists(path + suffix))
                {
                    File.Move(path + suffix, corruptPath + suffix);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LedgerUnusable(path, $"{detail}; it could not be set aside at '{corruptPath}': {ex.Message.TrimEnd('.')}");
        }

        return Load(formatKnown: true, out _) is { } again
            ? new LedgerUnusable(path, $"{detail}; it was set aside at '{corruptPath}' but a new ledger cannot be created: {again}")
            : new LedgerSetAside(path, corruptPath, detail);
    }

    private static string? WriteFormat(string formatPath)
    {
        try
        {
            using var stream = new FileStream(formatPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write("1"u8);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static bool Succeeded(UnfinishedWriteOutcome written) => written switch
    {
        UnfinishedRecorded => true,
        UnfinishedWriteFailed => false,
    };

    private UnfinishedWriteOutcome Write(string sql, string databaseKey, string? recordId)
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = ConnectionPragmas + sql;
            command.Parameters.AddWithValue("@key", databaseKey);
            if (recordId is not null)
            {
                command.Parameters.AddWithValue("@record", recordId);
            }

            command.ExecuteNonQuery();
            return new UnfinishedRecorded(databaseKey);
        }
        catch (SqliteException ex)
        {
            return new UnfinishedWriteFailed(ex.Message);
        }
    }
}
