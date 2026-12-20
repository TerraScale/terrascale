using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Cli;

internal static class TursoSqliteImporter
{
    private static ReadOnlySpan<byte> SqliteHeader => "SQLite format 3\0"u8;

    private static readonly string[] RowIdAliases = ["_rowid_", "rowid", "oid"];

    internal static async Task<MigrationStepOutcome> ImportAsync(
        MigrationOptions options,
        MigrationSink sink,
        CancellationToken ct)
    {
        if (Directory.Exists(options.InputPath))
        {
            return new MigrationError($"Expected a Turso database export file, but '{options.InputPath}' is a directory.");
        }

        if (!File.Exists(options.InputPath))
        {
            return new MigrationError($"Turso database export file not found: '{options.InputPath}'.");
        }

        if (await ValidateDatabaseHeaderAsync(options.InputPath, ct) is MigrationError headerErr)
        {
            return headerErr;
        }

        var fullPath = Path.GetFullPath(options.InputPath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString();

        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(ct);
            await ExecutePragmaAsync(connection, "PRAGMA query_only = ON;", ct);
            await ExecutePragmaAsync(connection, "PRAGMA busy_timeout = 5000;", ct);

            var discovered = await ListTablesAsync(connection, ct);
            if (discovered.Count == 0)
            {
                return new MigrationError($"Turso database export '{options.InputPath}' contains no user tables to migrate.");
            }

            return SelectTables(discovered, options) switch
            {
                MigrationError err => err,
                TableTargets targets => await ImportAllTablesAsync(connection, targets.Items, options, sink, ct),
            };
        }
        catch (SqliteException error)
        {
            return new MigrationError($"Could not read Turso database export '{options.InputPath}' (database error {error.SqliteExtendedErrorCode}).");
        }
    }

    private static async Task<MigrationStepOutcome> ImportAllTablesAsync(
        SqliteConnection connection,
        List<(string TableName, string Collection)> selected,
        MigrationOptions options,
        MigrationSink sink,
        CancellationToken ct)
    {
        var recordBuffer = new ArrayBufferWriter<byte>(4096);
        using var writer = new Utf8JsonWriter(recordBuffer, new JsonWriterOptions { SkipValidation = false });
        foreach (var (tableName, collection) in selected)
        {
            if (await ImportTableAsync(connection, tableName, collection, options, sink, recordBuffer, writer, ct) is MigrationError tableErr)
            {
                return tableErr;
            }
        }

        return await sink.FlushAsync(ct);
    }

    private static async Task<MigrationStepOutcome> ValidateDatabaseHeaderAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64, useAsync: true);
        if (stream.Length == 0)
        {
            return new MigrationError($"Turso database export file '{path}' is empty.");
        }

        if (stream.Length < SqliteHeader.Length)
        {
            return new MigrationError($"File '{path}' is not a valid Turso database export file.");
        }

        var header = new byte[SqliteHeader.Length];
        await stream.ReadExactlyAsync(header, ct);
        return header.AsSpan().SequenceEqual(SqliteHeader)
            ? new MigrationSuccess()
            : new MigrationError($"File '{path}' does not have a valid database file header. Export a local Turso database file before migrating.");
    }

    private static async Task ExecutePragmaAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static readonly string[] VirtualTableShadowSuffixes =
    [
        "_config",
        "_content",
        "_data",
        "_docsize",
        "_idx",
        "_node",
        "_parent",
        "_rowid",
        "_segdir",
        "_segments",
        "_stat",
    ];

    private static async Task<List<string>> ListTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var candidates = new List<string>();
        var virtualTables = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'libsql_%' AND name NOT LIKE '_litestream_%' ORDER BY name;";

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            var sql = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            if (sql.TrimStart().StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase))
            {
                virtualTables.Add(name);
                continue;
            }
            candidates.Add(name);
        }

        if (virtualTables.Count == 0)
        {
            return candidates;
        }

        var shadowTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vtab in virtualTables)
        {
            foreach (var suffix in VirtualTableShadowSuffixes)
            {
                shadowTables.Add(vtab + suffix);
            }
        }

        return candidates.Where(name => !shadowTables.Contains(name)).ToList();
    }

    private static TableTargetsOutcome SelectTables(List<string> discovered, MigrationOptions options)
    {
        var selected = new List<(string TableName, string Collection)>();
        var matchedOnly = options.Only is not null ? new HashSet<string>(StringComparer.Ordinal) : null;

        foreach (var tableName in discovered)
        {
            var derived = MigrationIdentity.DeriveCollectionName(tableName);
            if (options.Only is { } onlySet)
            {
                if (!onlySet.Contains(tableName) && !onlySet.Contains(derived))
                {
                    continue;
                }
                matchedOnly!.Add(tableName);
                matchedOnly.Add(derived);
            }

            selected.Add((tableName, derived));
        }

        if (options.Only is { } requested)
        {
            foreach (var name in requested)
            {
                if (!matchedOnly!.Contains(name))
                {
                    return new MigrationError($"Table '{name}' not found in '{options.InputPath}'. Available tables: {string.Join(", ", discovered)}.");
                }
            }
        }

        if (options.Collection is { } explicitCollection)
        {
            if (selected.Count != 1)
            {
                return new MigrationError(
                    $"--collection can only be used when migrating a single table, but {selected.Count} tables are selected. Narrow with --only TABLE.");
            }
            selected[0] = (selected[0].TableName, explicitCollection);
        }

        return new TableTargets(selected);
    }

    private static async Task<MigrationStepOutcome> ImportTableAsync(
        SqliteConnection connection,
        string tableName,
        string collection,
        MigrationOptions options,
        MigrationSink sink,
        ArrayBufferWriter<byte> recordBuffer,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (await sink.RegisterCollectionAsync(collection, tableName, ct) is MigrationError regErr)
        {
            return regErr;
        }

        var columns = await ReadTableColumnsAsync(connection, tableName, ct);
        if (columns.Count == 0)
        {
            return new MigrationError($"Table '{tableName}' has no columns.");
        }

        var idColumns = ResolveIdColumns(columns, options.IdField, out var missingIdField);
        if (missingIdField)
        {
            var available = string.Join(", ", columns.Select(static c => c.Name));
            return new MigrationError(
                $"Column '{options.IdField}' requested by --id-field was not found in table '{tableName}'. Available columns: {available}.");
        }

        var rowIdAlias = idColumns.Count == 0 ? await FindRowIdAliasAsync(connection, tableName, columns, ct) : null;
        var quotedTable = QuoteSqlIdentifier(tableName);
        var selectColumns = new StringBuilder();
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                selectColumns.Append(", ");
            }
            selectColumns.Append(QuoteSqlIdentifier(columns[i].Name));
        }
        if (rowIdAlias is not null)
        {
            selectColumns.Append(", ").Append(rowIdAlias).Append(" AS \"__ts_mig_rowid\"");
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {selectColumns} FROM {quotedTable};";
        await using var reader = await command.ExecuteReaderAsync(ct);

        var pkParts = new List<string>(idColumns.Count);
        long rowNumber = 0;
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            rowNumber++;
            var location = $"{tableName} row {rowNumber}";

            pkParts.Clear();
            var missingIdValue = false;
            for (var i = 0; i < idColumns.Count; i++)
            {
                var ordinal = idColumns[i];
                var keyValOutcome = ReadKeyPart(reader, ordinal, columns[ordinal].Name, location);
                switch (keyValOutcome)
                {
                    case MigrationError keyErr:
                        return keyErr;
                    case MissingKeyPart:
                        missingIdValue = true;
                        break;
                    case KeyPart part:
                        pkParts.Add(part.Value);
                        break;
                }
            }

            string docId;
            bool normalized;
            if (idColumns.Count > 0 && !missingIdValue)
            {
                (docId, normalized) = MigrationIdentity.ResolveCompositeDocumentId(pkParts, allowMissingIds: options.IdField is null);
            }
            else if (options.IdField is not null)
            {
                return new MigrationError($"Null or empty value for --id-field '{options.IdField}' at {location}.");
            }
            else if (rowIdAlias is not null && !reader.IsDBNull(columns.Count))
            {
                docId = MigrationIdentity.RowIdFallbackId(reader.GetInt64(columns.Count));
                normalized = false;
            }
            else
            {
                docId = MigrationIdentity.RowFallbackId(rowNumber, hasIdColumn: idColumns.Count > 0);
                normalized = false;
            }

            var blobCount = 0;
            recordBuffer.ResetWrittenCount();
            writer.Reset(recordBuffer);
            writer.WriteStartObject();
            for (var i = 0; i < columns.Count; i++)
            {
                var colName = columns[i].Name;
                if (string.Equals(colName, "id", StringComparison.Ordinal))
                {
                    if (idColumns.Count == 1 && idColumns[0] == i)
                    {
                        continue;
                    }
                    colName = MigrationIdentity.SourceIdField;
                }

                writer.WritePropertyName(colName);
                if (WriteSqliteCell(reader, i, colName, location, writer, ref blobCount) is MigrationError cellErr)
                {
                    return cellErr;
                }

                if (recordBuffer.WrittenCount + writer.BytesPending > MigrationLimits.MaxDocumentBytes)
                {
                    return new MigrationError($"Row at {location} exceeds the {MigrationLimits.MaxDocumentBytes}-byte document limit.");
                }
            }
            writer.WriteEndObject();
            writer.Flush();

            sink.RecordEncodedBlobs(collection, blobCount);
            if (await sink.AddDocumentAsync(collection, docId, normalized, recordBuffer.WrittenMemory, location, ct) is MigrationError addErr)
            {
                return addErr;
            }
        }

        return await sink.FlushAsync(ct);
    }

    private static async Task<List<SqliteColumn>> ReadTableColumnsAsync(SqliteConnection connection, string tableName, CancellationToken ct)
    {
        var columns = new List<SqliteColumn>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteSqlIdentifier(tableName)});";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var ordinal = columns.Count;
            var name = reader.GetString(1);
            var pkOrder = reader.GetInt32(5);
            columns.Add(new SqliteColumn(ordinal, name, pkOrder));
        }
        return columns;
    }

    private static List<int> ResolveIdColumns(List<SqliteColumn> columns, string? requestedIdField, out bool missingRequested)
    {
        missingRequested = false;
        if (requestedIdField is not null)
        {
            var idx = FindColumn(columns, requestedIdField);
            if (idx < 0)
            {
                missingRequested = true;
                return [];
            }
            return [idx];
        }

        var pk = columns.Where(static c => c.PkOrder > 0)
            .OrderBy(static c => c.PkOrder)
            .Select(static c => c.Ordinal)
            .ToList();
        if (pk.Count > 0)
        {
            return pk;
        }

        var idIdx = FindColumn(columns, "id");
        return idIdx >= 0 ? [idIdx] : [];
    }

    private static int FindColumn(List<SqliteColumn> columns, string name)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task<string?> FindRowIdAliasAsync(
        SqliteConnection connection,
        string tableName,
        List<SqliteColumn> columns,
        CancellationToken ct)
    {
        foreach (var alias in RowIdAliases)
        {
            if (columns.Any(c => string.Equals(c.Name, alias, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {alias} FROM {QuoteSqlIdentifier(tableName)} LIMIT 0;";
                await using var reader = await command.ExecuteReaderAsync(ct);
                return alias;
            }
            catch (SqliteException)
            {
                return null;
            }
        }

        return null;
    }

    private static KeyPartOutcome ReadKeyPart(SqliteDataReader reader, int ordinal, string columnName, string location)
    {
        if (reader.IsDBNull(ordinal))
        {
            return new MissingKeyPart();
        }

        var type = reader.GetFieldType(ordinal);
        if (type == typeof(long))
        {
            return new KeyPart(reader.GetInt64(ordinal).ToString(CultureInfo.InvariantCulture));
        }

        if (type == typeof(double))
        {
            var d = reader.GetDouble(ordinal);
            if (!double.IsFinite(d))
            {
                return new MigrationError($"Key column '{columnName}' at {location} contains a non-finite number.");
            }
            return new KeyPart(d.ToString("R", CultureInfo.InvariantCulture));
        }

        if (type == typeof(byte[]))
        {
            var length = reader.GetBytes(ordinal, 0, null, 0, 0);
            if (length <= 0)
            {
                return new MissingKeyPart();
            }
            if (length > 1024)
            {
                return new MigrationError($"Key column '{columnName}' at {location} is a {length}-byte BLOB, exceeding the 1024-byte key limit.");
            }
            var bytes = new byte[length];
            reader.GetBytes(ordinal, 0, bytes, 0, (int)length);
            return new KeyPart(Convert.ToHexStringLower(bytes));
        }

        var text = reader.GetString(ordinal);
        if (text.Length == 0)
        {
            return new MissingKeyPart();
        }
        if (MigrationIdentity.HasUnpairedSurrogate(text))
        {
            return new MigrationError($"Key column '{columnName}' at {location} contains an unpaired UTF-16 surrogate.");
        }
        return new KeyPart(text);
    }

    private static MigrationStepOutcome WriteSqliteCell(
        SqliteDataReader reader,
        int ordinal,
        string columnName,
        string location,
        Utf8JsonWriter writer,
        ref int blobCount)
    {
        if (reader.IsDBNull(ordinal))
        {
            writer.WriteNullValue();
            return new MigrationSuccess();
        }

        var type = reader.GetFieldType(ordinal);
        if (type == typeof(long))
        {
            writer.WriteNumberValue(reader.GetInt64(ordinal));
            return new MigrationSuccess();
        }

        if (type == typeof(double))
        {
            var real = reader.GetDouble(ordinal);
            if (!double.IsFinite(real))
            {
                return new MigrationError($"Column '{columnName}' at {location} contains a non-finite floating-point value.");
            }
            writer.WriteNumberValue(real);
            return new MigrationSuccess();
        }

        if (type == typeof(byte[]))
        {
            var length = reader.GetBytes(ordinal, 0, null, 0, 0);
            if (length > MigrationLimits.MaxRawBlobBytes)
            {
                return new MigrationError(
                    $"BLOB in column '{columnName}' at {location} is {length} bytes, exceeding the {MigrationLimits.MaxRawBlobBytes}-byte Base64 migration limit.");
            }
            var bytes = length == 0 ? [] : new byte[length];
            if (length > 0)
            {
                reader.GetBytes(ordinal, 0, bytes, 0, (int)length);
            }
            writer.WriteBase64StringValue(bytes);
            blobCount++;
            return new MigrationSuccess();
        }

        var text = reader.GetString(ordinal);
        if (MigrationIdentity.HasUnpairedSurrogate(text))
        {
            return new MigrationError($"Column '{columnName}' at {location} contains an unpaired UTF-16 surrogate.");
        }
        if (text.Length > MigrationLimits.MaxDocumentBytes / 3 && Encoding.UTF8.GetByteCount(text) > MigrationLimits.MaxDocumentBytes)
        {
            return new MigrationError($"Column '{columnName}' at {location} exceeds the {MigrationLimits.MaxDocumentBytes}-byte document limit.");
        }
        writer.WriteStringValue(text);
        return new MigrationSuccess();
    }

    private static string QuoteSqlIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private readonly record struct SqliteColumn(int Ordinal, string Name, int PkOrder);

    private readonly record struct TableTargets(List<(string TableName, string Collection)> Items);

    private readonly union TableTargetsOutcome(TableTargets, MigrationError);

    private readonly record struct KeyPart(string Value);

    private readonly record struct MissingKeyPart;

    private readonly union KeyPartOutcome(KeyPart, MissingKeyPart, MigrationError);
}
