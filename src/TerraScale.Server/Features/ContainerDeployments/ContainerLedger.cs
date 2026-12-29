using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Server.Features.Backups;
using TerraScale.Storage;

namespace TerraScale.Server.Features.ContainerDeployments;

internal sealed record LedgerRelease(
    long Version,
    string Image,
    string Kind,
    long? RollbackOf,
    DateTimeOffset RequestedAt,
    string? ObservedState,
    string? ObservedImage,
    string? Detail,
    DateTimeOffset? ObservedAt);

internal sealed record LedgerSnapshot(IReadOnlyList<LedgerRelease> Recent, LedgerRelease? Active)
{
    internal LedgerRelease? Requested => Recent.Count == 0 ? null : Recent[0];

    internal long Version => Requested?.Version ?? 0;
}

internal readonly record struct LedgerReady(string Path);

internal readonly record struct LedgerWritten(long Version, bool Replayed);

internal readonly union LedgerStartOutcome(LedgerReady, ContainerError);

internal readonly union LedgerReadOutcome(LedgerSnapshot, ContainerError);

internal readonly union LedgerWriteOutcome(LedgerWritten, ContainerError);

internal sealed partial class ContainerLedger(string path, BackupObjectStorage? backupStorage = null) : IDisposable
{
    internal const long ContractVersion = 1;
    internal const int HistoryLimit = 20;
    internal const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    internal const string BackupObjectKey = "system/container-ledger/latest.db";
    internal const string BackupHashKey = "system/container-ledger/latest.sha256";
    private const long MaxBackupRestoreBytes = 64L * 1024 * 1024;
    private readonly SemaphoreSlim _backupGate = new(1, 1);

    public void Dispose() => _backupGate.Dispose();

    private const string ConnectionPragmas = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS releases (
            project_id TEXT NOT NULL,
            service TEXT NOT NULL,
            version INTEGER NOT NULL CHECK (version > 0),
            image TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('deploy', 'rollback')),
            rollback_of INTEGER,
            requested_at TEXT NOT NULL,
            PRIMARY KEY (project_id, service, version)
        ) STRICT, WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS release_requests (
            project_id TEXT NOT NULL,
            service TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            version INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (project_id, service, idempotency_key)
        ) STRICT, WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS observations (
            project_id TEXT NOT NULL,
            service TEXT NOT NULL,
            version INTEGER NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('applying', 'active', 'failed')),
            image TEXT NOT NULL,
            detail TEXT CHECK (detail IS NULL OR length(detail) <= 500),
            observed_at TEXT NOT NULL,
            PRIMARY KEY (project_id, service, version)
        ) STRICT, WITHOUT ROWID;
        """;

    private const string ReleaseColumns = """
        SELECT r.version, r.image, r.kind, r.rollback_of, r.requested_at, o.state, o.image, o.detail, o.observed_at
        FROM releases r
        LEFT JOIN observations o ON o.project_id = r.project_id AND o.service = r.service AND o.version = r.version
        WHERE r.project_id = @project AND r.service = @service
        """;

    private const string ActiveFilter = " AND o.state = 'active' AND o.image = r.image";

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = true,
    }.ToString();

    private volatile bool _ready;

    internal bool IsReady => _ready;

    internal async ValueTask<LedgerStartOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(path);
            if (directory is { Length: > 0 })
            {
                Directory.CreateDirectory(directory);
            }

            if (!File.Exists(path) && backupStorage is not null)
            {
                await TryRestoreAsync(cancellationToken);
            }

            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            command.CommandText = "PRAGMA user_version;";
            var version = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
            if (version > ContractVersion)
            {
                return ContainerError.Unavailable("The container release ledger uses a newer contract version.");
            }

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            command.Transaction = transaction;
            command.CommandText = SchemaSql + $"PRAGMA user_version = {ContractVersion.ToString(CultureInfo.InvariantCulture)};";
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _ready = true;
            return new LedgerReady(path);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            return ContainerError.Unavailable("The container release ledger cannot be opened.");
        }
    }

    internal async ValueTask<LedgerReadOutcome> ReadAsync(string projectId, string service, CancellationToken cancellationToken)
    {
        if (!_ready)
        {
            return ContainerError.Storage();
        }

        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            return await SnapshotAsync(connection, null, projectId, service, cancellationToken);
        }
        catch (SqliteException)
        {
            return ContainerError.Storage();
        }
    }

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var pragmas = connection.CreateCommand();
            pragmas.CommandText = ConnectionPragmas;
            await pragmas.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async ValueTask<LedgerSnapshot> SnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string projectId,
        string service,
        CancellationToken cancellationToken)
    {
        var recent = await ReleasesAsync(connection, transaction, projectId, service,
            " ORDER BY r.version DESC LIMIT @limit;", [("@limit", HistoryLimit)], cancellationToken);
        var active = await ReleasesAsync(connection, transaction, projectId, service,
            ActiveFilter + " ORDER BY r.version DESC LIMIT 1;", [], cancellationToken);
        return new LedgerSnapshot(recent, active.Count == 0 ? null : active[0]);
    }

    private static async ValueTask<List<LedgerRelease>> ReleasesAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string projectId,
        string service,
        string tail,
        IReadOnlyList<(string Name, long Value)> extra,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ReleaseColumns + tail;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@service", service);
        foreach (var (name, value) in extra)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var releases = new List<LedgerRelease>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            releases.Add(new LedgerRelease(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                ParseTime(reader.GetString(4)) ?? DateTimeOffset.UnixEpoch,
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8))));
        }

        return releases;
    }

    internal async ValueTask BackupAsync(CancellationToken cancellationToken)
    {
        if (!_ready || backupStorage is null)
        {
            return;
        }

        await _backupGate.WaitAsync(cancellationToken);
        string? tempPath = null;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(path) ?? ".";
            Directory.CreateDirectory(directory);
            tempPath = System.IO.Path.Combine(directory, $".ledger-backup-{Guid.NewGuid():N}.db");
            await using (var source = await OpenAsync(cancellationToken))
            {
                var destCs = new SqliteConnectionStringBuilder
                {
                    DataSource = tempPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false,
                }.ToString();
                await using var dest = new SqliteConnection(destCs);
                await dest.OpenAsync(cancellationToken);
                source.BackupDatabase(dest);
            }

            string hash;
            await using (var stream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            }

            _ = await backupStorage.Client.PutFileAsync(BackupObjectKey, tempPath, cancellationToken: cancellationToken);
            _ = await backupStorage.Client.PutBytesAsync(BackupHashKey, Encoding.ASCII.GetBytes(hash), cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }

            _backupGate.Release();
        }
    }

    private async ValueTask TryRestoreAsync(CancellationToken cancellationToken)
    {
        if (backupStorage is null)
        {
            return;
        }

        var dbOutcome = await backupStorage.Client.GetBytesAsync(BackupObjectKey, MaxBackupRestoreBytes, true, cancellationToken);
        if (dbOutcome is not ObjectBytes found || found.Content.Length == 0)
        {
            return;
        }

        var hashOutcome = await backupStorage.Client.GetBytesAsync(BackupHashKey, 256, true, cancellationToken);
        if (hashOutcome is ObjectBytes hashFound)
        {
            var expected = Encoding.ASCII.GetString(hashFound.Content).Trim();
            var actual = Convert.ToHexStringLower(SHA256.HashData(found.Content));
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                return;
            }
        }

        var directory = System.IO.Path.GetDirectoryName(path) ?? ".";
        var tempPath = System.IO.Path.Combine(directory, $".ledger-restore-{Guid.NewGuid():N}.db");
        try
        {
            await File.WriteAllBytesAsync(tempPath, found.Content, cancellationToken);
            var verifyCs = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            await using (var verify = new SqliteConnection(verifyCs))
            {
                await verify.OpenAsync(cancellationToken);
                await using var check = verify.CreateCommand();
                check.CommandText = "PRAGMA integrity_check;";
                var result = check.ExecuteScalar()?.ToString();
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            if (!File.Exists(path))
            {
                File.Move(tempPath, path, overwrite: false);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTime(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
