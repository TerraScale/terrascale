using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string SchemaMigrationInspectIndexesSql =
        "SELECT name, sql FROM sqlite_schema WHERE type = 'index' AND tbl_name = @table AND sql IS NOT NULL;";
    private const string SchemaMigrationInspectTableSql =
        "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = @table LIMIT 1;";
    private const string SchemaMigrationTriggerCountSql =
        "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'trigger' AND tbl_name = @table;";

    private readonly record struct LegacyIndexUpgrade(string SqliteName, string LegacySql, string CompactSql);

    private readonly record struct SchemaIndexRow(string Name, string Sql);

    private readonly record struct SchemaMigrationPlan(
        CompiledCollection Compiled,
        Dictionary<string, LegacyIndexUpgrade> LegacyIndexUpgrades,
        bool NeedsIndexUpgrade,
        bool NeedsTableCheckUpgrade);

    [GeneratedRegex(@"json_valid\(\""(f_[a-z][a-z0-9_]*)\""\)", RegexOptions.CultureInvariant)]
    private static partial Regex MigrationLegacyJsonValidCheckRegex();

    [GeneratedRegex(@"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:""([^""]+)""|([^\s(]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MigrationCreateTableHeaderRegex();

    private async ValueTask<StoragePhaseResult<int>> MigrateCollectionSchemaAndIndexesAsync(
        string databaseKey,
        CompiledSchemaCatalog catalog,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog.Collections.Count == 0)
        {
            return 0;
        }

        var plans = await BuildSchemaMigrationPlansAsync(databaseKey, catalog, cancellationToken).ConfigureAwait(false);
        if (plans is not List<SchemaMigrationPlan> planList)
        {
            return PropagatePhase<List<SchemaMigrationPlan>, int>(plans);
        }

        var totalUpgraded = 0;
        for (var i = 0; i < planList.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = planList[i];
            var tableUpgraded = false;
            if (plan.NeedsTableCheckUpgrade)
            {
                var tblOutcome = await UpgradeCollectionJsonCheckConstraintsAsync(
                    databaseKey,
                    plan.Compiled,
                    plan.LegacyIndexUpgrades,
                    batchPause,
                    cancellationToken).ConfigureAwait(false);
                if (tblOutcome is int tblCount)
                {
                    totalUpgraded += tblCount;
                    tableUpgraded = tblCount > 0;
                }
                else
                {
                    return tblOutcome;
                }
            }

            if (plan.NeedsIndexUpgrade && !tableUpgraded)
            {
                var idxOutcome = await UpgradeCollectionExpressionIndexesAsync(
                    databaseKey,
                    plan.Compiled,
                    plan.LegacyIndexUpgrades,
                    batchPause,
                    cancellationToken).ConfigureAwait(false);
                if (idxOutcome is int idxCount) { totalUpgraded += idxCount; }
                else { return idxOutcome; }
            }
        }

        return totalUpgraded;
    }

    private async ValueTask<StoragePhaseResult<List<SchemaMigrationPlan>>> BuildSchemaMigrationPlansAsync(
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        var slot = _hot.TryEnterMaintenanceReader(databaseKey);
        if (slot is null) { return new StorageMigrationCold(databaseKey); }

        IReadOnlyList<SchemaStorageObject> rows;
        try
        {
            if (slot.State != HotState.Hot || !File.Exists(slot.Path)) { return new StorageMigrationCold(databaseKey); }
            await using var readConn = await OpenStorageMigrationReadOnlyAsync(slot.Path, cancellationToken).ConfigureAwait(false);
            if (readConn is null) { return new List<SchemaMigrationPlan>(0); }

            var queried = await SqliteAdapter.QueryAsync(
                readConn,
                null,
                CompiledCollectionStorage.InspectSql,
                [],
                static reader => new SchemaStorageObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
                cancellationToken).ConfigureAwait(false);
            if (queried is not IReadOnlyList<SchemaStorageObject> found)
            {
                return (StoragePhaseResult<List<SchemaMigrationPlan>>)MapQueryFailure(queried);
            }

            rows = found;
        }
        finally
        {
            slot.ExitReader();
        }

        var tableSqlByName = new Dictionary<string, string>(StringComparer.Ordinal);
        var indexesByTable = new Dictionary<string, List<SchemaIndexRow>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Type == "table")
            {
                tableSqlByName[row.Name] = row.Sql;
            }
            else if (row.Type == "index")
            {
                if (!indexesByTable.TryGetValue(row.TableName, out var list))
                {
                    list = [];
                    indexesByTable[row.TableName] = list;
                }

                list.Add(new SchemaIndexRow(row.Name, row.Sql));
            }
        }

        var plans = new List<SchemaMigrationPlan>();
        foreach (var compiled in catalog.Collections.Values.OrderBy(static c => c.Schema.Name, StringComparer.Ordinal))
        {
            var tableName = Identifiers.CollectionTable(compiled.Schema.Name);
            var upgrades = CollectLegacyIndexUpgrades(compiled.Schema);
            var needsIndexUpgrade = false;
            if (upgrades.Count > 0 && indexesByTable.TryGetValue(tableName, out var presentIndexes))
            {
                for (var i = 0; i < presentIndexes.Count; i++)
                {
                    var present = presentIndexes[i];
                    if (upgrades.TryGetValue(present.Name, out var candidate)
                        && DefaultIndexes.SameIndexText(present.Sql, candidate.LegacySql))
                    {
                        needsIndexUpgrade = true;
                        break;
                    }
                }
            }

            var needsTableCheckUpgrade = tableSqlByName.TryGetValue(tableName, out var tableSql)
                && FindLegacyJsonCheckColumns(compiled.Schema, tableSql).Count > 0;

            if (needsIndexUpgrade || needsTableCheckUpgrade)
            {
                plans.Add(new SchemaMigrationPlan(compiled, upgrades, needsIndexUpgrade, needsTableCheckUpgrade));
            }
        }

        return plans;
    }

    private static Dictionary<string, LegacyIndexUpgrade> CollectLegacyIndexUpgrades(CollectionDefinition schema)
    {
        var upgrades = new Dictionary<string, LegacyIndexUpgrade>(StringComparer.Ordinal);
        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var index = schema.Indexes[i];
            if (SchemaCompiler.IsRedundantDeclaredIndex(schema, index))
            {
                continue;
            }

            var legacyOutcome = SchemaCompiler.BuildCreateIndexSql(schema, index, compact: false);
            var compactOutcome = SchemaCompiler.BuildCreateIndexSql(schema, index, compact: true);
            if (legacyOutcome is DdlSql legacyDdl
                && compactOutcome is DdlSql compactDdl
                && !DefaultIndexes.SameIndexText(legacyDdl.Sql, compactDdl.Sql))
            {
                var sqliteName = Identifiers.IndexName(schema.Name, index.Name);
                upgrades[sqliteName] = new LegacyIndexUpgrade(sqliteName, legacyDdl.Sql, compactDdl.Sql);
            }
        }

        return upgrades;
    }

    private async ValueTask<StoragePhaseResult<int>> UpgradeCollectionExpressionIndexesAsync(
        string databaseKey,
        CompiledCollection compiled,
        Dictionary<string, LegacyIndexUpgrade> legacyIndexUpgrades,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        var upgraded = 0;
        var tableName = Identifiers.CollectionTable(compiled.Schema.Name);

        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            var slot = GetHotMigrationSlot(databaseKey);
            if (slot is null) { return new StorageMigrationCold(databaseKey); }

            slot.ReleaseLive();

            var opened = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (opened is DatabaseAbsent) { return new StorageMigrationCold(databaseKey); }
            if (opened is SqliteBusy busy) { return StorageFailure.Busy(busy.Detail); }
            if (opened is SqliteStorageFailure openFailure) { return new StorageFailure(openFailure.Detail); }
            if (opened is not SqliteConnection conn) { return new StorageFailure("Unexpected database open result during index migration."); }

            await using (conn.ConfigureAwait(false))
            {
                if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
                {
                    return refused;
                }

                await using var tx = transaction;
                var presentOutcome = await SqliteAdapter.QueryAsync(
                    conn,
                    tx,
                    SchemaMigrationInspectIndexesSql,
                    [("@table", tableName)],
                    static reader => new SchemaIndexRow(reader.GetString(0), reader.GetString(1)),
                    cancellationToken).ConfigureAwait(false);
                if (presentOutcome is not IReadOnlyList<SchemaIndexRow> presentIndexes)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return (StoragePhaseResult<int>)MapQueryFailure(presentOutcome);
                }

                var toUpgrade = new List<LegacyIndexUpgrade>();
                for (var i = 0; i < presentIndexes.Count; i++)
                {
                    var present = presentIndexes[i];
                    if (legacyIndexUpgrades.TryGetValue(present.Name, out var candidate)
                        && DefaultIndexes.SameIndexText(present.Sql, candidate.LegacySql))
                    {
                        toUpgrade.Add(candidate);
                    }
                }

                if (toUpgrade.Count == 0)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return 0;
                }

                await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);

                for (var i = 0; i < toUpgrade.Count; i++)
                {
                    var item = toUpgrade[i];
                    var dropSql = $"DROP INDEX IF EXISTS {Identifiers.Quote(item.SqliteName)};";
                    var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, dropSql, [], cancellationToken).ConfigureAwait(false))
                        ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, item.CompactSql, [], cancellationToken).ConfigureAwait(false));
                    if (failure is { } writeFailure)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return writeFailure;
                    }

                    upgraded++;
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
                {
                    return commitFailure;
                }

                InvalidateCatalog(databaseKey);
            }
        }

        await PauseAfterMigrationBatchAsync(batchPause, cancellationToken).ConfigureAwait(false);
        return upgraded;
    }

    private async ValueTask<StoragePhaseResult<int>> UpgradeCollectionJsonCheckConstraintsAsync(
        string databaseKey,
        CompiledCollection compiled,
        Dictionary<string, LegacyIndexUpgrade> legacyIndexUpgrades,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        var schema = compiled.Schema;
        var tableName = Identifiers.CollectionTable(schema.Name);
        var upgraded = 0;

        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            var slot = GetHotMigrationSlot(databaseKey);
            if (slot is null) { return new StorageMigrationCold(databaseKey); }

            if (!HasEnoughFreeSpaceForTableRebuild(slot.Path, FileLength(slot.Path) + FileLength($"{slot.Path}-wal")))
            {
                return 0;
            }

            slot.ReleaseLive();

            var opened = await SqliteAdapter.OpenDirectAsync(slot.Path, cancellationToken).ConfigureAwait(false);
            if (opened is SqliteBusy busy) { return StorageFailure.Busy(busy.Detail); }
            if (opened is SqliteStorageFailure openFailure) { return new StorageFailure(openFailure.Detail); }
            if (opened is not SqliteConnection conn) { return new StorageFailure("Unexpected database open result during table check migration."); }

            await using (conn.ConfigureAwait(false))
            {
                var tableSqlOutcome = await SqliteAdapter.ScalarAsync(
                    conn,
                    null,
                    SchemaMigrationInspectTableSql,
                    [("@table", tableName)],
                    cancellationToken).ConfigureAwait(false);
                if (tableSqlOutcome is SqliteBusy tBusy) { return StorageFailure.Busy(tBusy.Detail); }
                if (tableSqlOutcome is SqliteStorageFailure tFail) { return new StorageFailure(tFail.Detail); }
                if (tableSqlOutcome is not SqliteScalarValue { Value: string tableSql }) { return 0; }

                var colsToUpgrade = FindLegacyJsonCheckColumns(schema, tableSql);
                if (colsToUpgrade.Count == 0) { return 0; }

                var triggerOutcome = await SqliteAdapter.ScalarAsync(
                    conn,
                    null,
                    SchemaMigrationTriggerCountSql,
                    [("@table", tableName)],
                    cancellationToken).ConfigureAwait(false);
                if (triggerOutcome is SqliteBusy trigBusy) { return StorageFailure.Busy(trigBusy.Detail); }
                if (triggerOutcome is SqliteStorageFailure trigFail) { return new StorageFailure(trigFail.Detail); }
                if (triggerOutcome is not SqliteScalarValue { Value: long triggerCount } || triggerCount > 0) { return 0; }

                if (!TryRewriteCreateTableSql(schema.Name, tableName, tableSql, colsToUpgrade, out var tempTableName, out var createTempTableSql))
                {
                    return 0;
                }

                var quotedTable = Identifiers.Quote(tableName);
                var tableInfoOutcome = await SqliteAdapter.QueryAsync(
                    conn,
                    null,
                    $"PRAGMA table_info({quotedTable});",
                    [],
                    static reader => reader.GetString(1),
                    cancellationToken).ConfigureAwait(false);
                if (tableInfoOutcome is not IReadOnlyList<string> colNames || colNames.Count == 0)
                {
                    return tableInfoOutcome is IReadOnlyList<string>
                        ? 0
                        : (StoragePhaseResult<int>)MapQueryFailure(tableInfoOutcome);
                }

                var indexesOutcome = await SqliteAdapter.QueryAsync(
                    conn,
                    null,
                    SchemaMigrationInspectIndexesSql,
                    [("@table", tableName)],
                    static reader => new SchemaIndexRow(reader.GetString(0), reader.GetString(1)),
                    cancellationToken).ConfigureAwait(false);
                if (indexesOutcome is not IReadOnlyList<SchemaIndexRow> presentIndexes)
                {
                    return (StoragePhaseResult<int>)MapQueryFailure(indexesOutcome);
                }

                var indexesToCreate = new List<string>(presentIndexes.Count);
                for (var i = 0; i < presentIndexes.Count; i++)
                {
                    var present = presentIndexes[i];
                    if (legacyIndexUpgrades.TryGetValue(present.Name, out var candidate)
                        && DefaultIndexes.SameIndexText(present.Sql, candidate.LegacySql))
                    {
                        indexesToCreate.Add(candidate.CompactSql);
                    }
                    else
                    {
                        indexesToCreate.Add(EnsureTerminatedSql(present.Sql));
                    }
                }

                var quotedCols = string.Join(", ", colNames.Select(Identifiers.Quote));
                var quotedTempTable = Identifiers.Quote(tempTableName);
                var pragmaOnOutcome = await SqliteAdapter.ExecuteAsync(
                    conn,
                    null,
                    "PRAGMA foreign_keys = OFF; PRAGMA legacy_alter_table = ON;",
                    [],
                    cancellationToken).ConfigureAwait(false);
                if (MapReplicationWriteFailure(pragmaOnOutcome) is { } pragmaOnFailure)
                {
                    return pragmaOnFailure;
                }

                try
                {
                    var txOutcome = await RebuildCollectionTableInTxAsync(
                        conn,
                        quotedTable,
                        quotedTempTable,
                        createTempTableSql,
                        quotedCols,
                        indexesToCreate,
                        cancellationToken).ConfigureAwait(false);
                    if (txOutcome is int count) { upgraded = count; }
                    else { return txOutcome; }
                }
                finally
                {
                    try
                    {
                        _ = await SqliteAdapter.ExecuteAsync(
                            conn,
                            null,
                            "PRAGMA legacy_alter_table = OFF; PRAGMA foreign_keys = ON;",
                            [],
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                    {
                    }
                }

                if (upgraded > 0)
                {
                    InvalidateCatalog(databaseKey);
                }
            }
        }

        if (upgraded > 0)
        {
            await PauseAfterMigrationBatchAsync(batchPause, cancellationToken).ConfigureAwait(false);
        }

        return upgraded;
    }

    private static async ValueTask<StoragePhaseResult<int>> RebuildCollectionTableInTxAsync(
        SqliteConnection conn,
        string quotedTable,
        string quotedTempTable,
        string createTempTableSql,
        string quotedCols,
        List<string> indexesToCreate,
        CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
        {
            return refused;
        }

        await using var tx = transaction;
        var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, $"DROP TABLE IF EXISTS {quotedTempTable};", [], cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, EnsureTerminatedSql(createTempTableSql), [], cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, $"INSERT INTO {quotedTempTable} (rowid, {quotedCols}) SELECT rowid, {quotedCols} FROM {quotedTable};", [], cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, $"DROP TABLE {quotedTable};", [], cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, $"ALTER TABLE {quotedTempTable} RENAME TO {quotedTable};", [], cancellationToken).ConfigureAwait(false));
        if (failure is { } rebuildFailure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return rebuildFailure;
        }

        await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < indexesToCreate.Count; i++)
        {
            if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, indexesToCreate[i], [], cancellationToken).ConfigureAwait(false)) is { } indexFailure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return indexFailure;
            }
        }

        var fkOutcome = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "PRAGMA foreign_key_check;",
            [],
            static _ => 1,
            cancellationToken).ConfigureAwait(false);
        if (fkOutcome is not IReadOnlyList<int> fkRows)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return (StoragePhaseResult<int>)MapQueryFailure(fkOutcome);
        }

        if (fkRows.Count > 0)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return 0;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        return 1;
    }

    private static HashSet<string> FindLegacyJsonCheckColumns(CollectionDefinition schema, string tableSql)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (schema.Mode == CollectionMode.Schemaless
            || schema.Fields.Count == 0
            || !tableSql.Contains("json_valid(", StringComparison.Ordinal))
        {
            return result;
        }

        HashSet<string>? uniqueIndexFields = null;
        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var idx = schema.Indexes[i];
            if (!idx.Unique) { continue; }
            for (var j = 0; j < idx.Fields.Count; j++)
            {
                var fieldName = idx.Fields[j];
                if (!fieldName.Contains('.', StringComparison.Ordinal))
                {
                    (uniqueIndexFields ??= new HashSet<string>(StringComparer.Ordinal)).Add(fieldName);
                }
            }
        }

        var eligibleColumns = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type != FieldType.Json
                || field.Unique
                || (uniqueIndexFields is not null && uniqueIndexFields.Contains(field.Name)))
            {
                continue;
            }

            eligibleColumns.Add(Identifiers.FieldColumn(field.Name));
        }

        if (eligibleColumns.Count == 0)
        {
            return result;
        }

        foreach (Match match in MigrationLegacyJsonValidCheckRegex().Matches(tableSql))
        {
            var colName = match.Groups[1].Value;
            if (eligibleColumns.Contains(colName)
                && !tableSql.Contains($"typeof(\"{colName}\") = 'blob'", StringComparison.Ordinal))
            {
                result.Add(colName);
            }
        }

        return result;
    }

    private static bool TryRewriteCreateTableSql(
        string collectionName,
        string tableName,
        string tableSql,
        HashSet<string> colsToUpgrade,
        out string tempTableName,
        out string rewrittenSql)
    {
        tempTableName = string.Concat("__ts_mig_", collectionName);
        rewrittenSql = string.Empty;

        var header = MigrationCreateTableHeaderRegex().Match(tableSql);
        if (!header.Success)
        {
            return false;
        }

        var matchedName = header.Groups[1].Success ? header.Groups[1].Value : header.Groups[2].Value;
        if (!string.Equals(matchedName, tableName, StringComparison.Ordinal))
        {
            return false;
        }

        var rewritten = string.Concat(
            "CREATE TABLE ",
            Identifiers.Quote(tempTableName),
            tableSql.AsSpan(header.Length));

        foreach (var colName in colsToUpgrade)
        {
            rewritten = ReplaceJsonValidInsideCheck(rewritten, colName, out var replacements);
            if (replacements == 0)
            {
                return false;
            }
        }

        if (string.Equals(rewritten, tableSql, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var colName in colsToUpgrade)
        {
            if (!rewritten.Contains($"typeof(\"{colName}\") = 'blob'", StringComparison.Ordinal))
            {
                return false;
            }
        }

        rewrittenSql = rewritten;
        return true;
    }

    private static string ReplaceJsonValidInsideCheck(string sql, string colName, out int replacements)
    {
        var legacy = $"json_valid(\"{colName}\")";
        var upgraded = $"(typeof(\"{colName}\") = 'blob' OR json_valid(\"{colName}\"))";
        var sb = new StringBuilder(sql.Length + upgraded.Length);
        var checkDepth = 0;
        var waitingForCheckParen = false;
        replacements = 0;

        for (var i = 0; i < sql.Length;)
        {
            var ch = sql[i];
            if (checkDepth > 0
                && sql.AsSpan(i).StartsWith(legacy, StringComparison.Ordinal)
                && (i == 0 || !IsSqlIdentChar(sql[i - 1])))
            {
                sb.Append(upgraded);
                i += legacy.Length;
                replacements++;
                continue;
            }

            if (ch == '\'' || ch == '"')
            {
                var quote = ch;
                sb.Append(ch);
                i++;
                while (i < sql.Length)
                {
                    var inner = sql[i];
                    sb.Append(inner);
                    i++;
                    if (inner == quote)
                    {
                        if (i < sql.Length && sql[i] == quote)
                        {
                            sb.Append(sql[i]);
                            i++;
                            continue;
                        }

                        break;
                    }
                }

                continue;
            }

            if (checkDepth == 0)
            {
                if (!waitingForCheckParen
                    && i + 5 <= sql.Length
                    && sql.AsSpan(i, 5).Equals("CHECK", StringComparison.OrdinalIgnoreCase)
                    && (i == 0 || !IsSqlIdentChar(sql[i - 1]))
                    && (i + 5 == sql.Length || !IsSqlIdentChar(sql[i + 5])))
                {
                    sb.Append(sql, i, 5);
                    i += 5;
                    waitingForCheckParen = true;
                    continue;
                }

                if (waitingForCheckParen)
                {
                    if (ch == '(')
                    {
                        checkDepth = 1;
                        waitingForCheckParen = false;
                    }
                    else if (!char.IsWhiteSpace(ch))
                    {
                        waitingForCheckParen = false;
                    }
                }

                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '(') { checkDepth++; }
            else if (ch == ')') { checkDepth--; }

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    private static bool IsSqlIdentChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private static bool HasEnoughFreeSpaceForTableRebuild(string dbPath, long dbTotalBytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            var requiredBytes = checked(dbTotalBytes + StorageMigrationVacuumHeadroomBytes);
            return new DriveInfo(directory).AvailableFreeSpace > requiredBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return false;
        }
    }

    private static string EnsureTerminatedSql(string sql)
    {
        var trimmed = sql.TrimEnd();
        return trimmed.EndsWith(';') ? trimmed : $"{trimmed};";
    }
}
