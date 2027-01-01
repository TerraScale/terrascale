using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<AlterCollectionOutcome> SetCollectionDescriptionAsync(
        string databaseKey,
        string collectionName,
        SetCollectionDescriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Description is null)
        {
            return new EngineValidationFailure("Provide a description or an empty string to clear it.");
        }

        var description = CollectionDescription.Normalize(request.Description);
        if (CollectionDescription.Validate(description) is { } error)
        {
            return new EngineValidationFailure(error);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenForSchemaChangeAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunSchemaChangeAsync(conn, databaseKey, collectionName,
                (_, schema) => PlanDescription(schema, description, request.ExpectedDescription), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static SchemaChangePlanOutcome PlanDescription(CollectionDefinition schema, string? description, string? expected)
    {
        if (schema.Description == description)
        {
            return (AlterCollectionOutcome)schema;
        }
        if (expected is not null && CollectionDescription.Normalize(expected) != schema.Description)
        {
            return (AlterCollectionOutcome)new EngineValidationFailure("The description changed while you were editing. Copy your text and reload to review the latest description.");
        }

        var updated = schema with { Description = description };
        return new SchemaChangePlan(
            updated,
            OpLogKinds.CollectionDescriptionSet,
            EngineJson.SerializeCollectionDescription(new CollectionDescriptionPayload(schema.Name, description ?? string.Empty)),
            (conn, tx, now, ct) => ApplyCollectionMetadataAsync(conn, tx, updated, now, ct));
    }

    public async ValueTask<AlterCollectionOutcome> DropFieldAsync(
        string databaseKey,
        string collectionName,
        string fieldName,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidName(collectionName) || !Identifiers.IsValidName(fieldName))
        {
            return new EngineValidationFailure("Invalid collection or field name.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenForSchemaChangeAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunSchemaChangeAsync(conn, databaseKey, collectionName, (schemas, schema) => PlanDropField(schemas, schema, fieldName), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AlterCollectionOutcome> DropRelationAsync(
        string databaseKey,
        string collectionName,
        string relationName,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidName(collectionName) || !Identifiers.IsValidName(relationName))
        {
            return new EngineValidationFailure("Invalid collection or relation name.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenForSchemaChangeAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunSchemaChangeAsync(conn, databaseKey, collectionName, (_, schema) => PlanDropRelation(schema, relationName), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<ListIndexesOutcome> ListIndexesAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidName(collectionName))
        {
            return new CollectionNotFound(collectionName ?? string.Empty);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunListIndexesAsync(conn, collectionName, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ListIndexesOutcome> RunListIndexesAsync(SqliteConnection conn, string collectionName, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                Dictionary<string, CollectionDefinition> map when map.TryGetValue(collectionName, out var schema) => DescribeIndexes(schema),
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
                StorageFailure f => f,
            };
        }
    }

    private static List<IndexInfo> DescribeIndexes(CollectionDefinition schema)
    {
        var indexes = new List<IndexInfo>(schema.Indexes.Count + schema.Fields.Count);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Unique)
            {
                indexes.Add(new IndexInfo($"{schema.Fields[i].Name}_unique", [schema.Fields[i].Name], true, true));
            }
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            indexes.Add(new IndexInfo(schema.Indexes[i].Name, schema.Indexes[i].Fields, schema.Indexes[i].Unique, false));
        }

        return indexes;
    }

    private readonly record struct SchemaChangePlan(CollectionDefinition Updated, string Kind, string Payload, Func<SqliteConnection, SqliteTransaction, string, CancellationToken, ValueTask<SchemaDdlOutcome>> Apply);

    private readonly union SchemaChangePlanOutcome(SchemaChangePlan, AlterCollectionOutcome);

    private async ValueTask<AlterCollectionOutcome> RunSchemaChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        Func<Dictionary<string, CollectionDefinition>, CollectionDefinition, SchemaChangePlanOutcome> plan,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            var schemas = loaded switch
            {
                Dictionary<string, CollectionDefinition> map => map,
                StorageFailure => null,
            };
            if (schemas is null)
            {
                return loaded switch
                {
                    StorageFailure f => f,
                    Dictionary<string, CollectionDefinition> => new StorageFailure("Collection catalog could not be loaded."),
                };
            }

            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            return plan(schemas, schema) switch
            {
                AlterCollectionOutcome rejected => rejected,
                SchemaChangePlan accepted => await CommitPlannedChangeAsync(conn, databaseKey, accepted, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> CommitPlannedChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        SchemaChangePlan plan,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var ddl = await plan.Apply(conn, tx, now, cancellationToken).ConfigureAwait(false);
        return await CommitSchemaChangeAsync(
            conn,
            tx,
            databaseKey,
            plan.Updated,
            ddl,
            new PendingOp(plan.Kind, plan.Updated.Name, null, plan.Payload),
            cancellationToken).ConfigureAwait(false);
    }

    private static SchemaChangePlanOutcome PlanDropField(
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string fieldName)
    {
        var validated = ValidateDropField(schemas, schema, fieldName);
        return validated switch
        {
            SchemaValidationError err => (AlterCollectionOutcome)new EngineValidationFailure(err.Message),
            CollectionDefinition updated => new SchemaChangePlan(
                updated,
                OpLogKinds.CollectionDropField,
                EngineJson.SerializeCollectionDropField(new CollectionDropFieldPayload(schema.Name, fieldName)),
                (conn, tx, now, ct) => ApplyDropFieldDdlAsync(conn, tx, schema, updated, fieldName, now, ct)),
        };
    }

    private static SchemaChangePlanOutcome PlanDropRelation(CollectionDefinition schema, string relationName)
    {
        var validated = ValidateDropRelation(schema, relationName);
        return validated switch
        {
            SchemaValidationError err => (AlterCollectionOutcome)new EngineValidationFailure(err.Message),
            CollectionDefinition updated => new SchemaChangePlan(
                updated,
                OpLogKinds.CollectionDropRelation,
                EngineJson.SerializeCollectionDropRelation(new CollectionDropRelationPayload(schema.Name, relationName)),
                (conn, tx, now, ct) => ApplyCollectionMetadataAsync(conn, tx, updated, now, ct)),
        };
    }

    internal static ValidateSchemaOutcome ValidateAddField(
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        FieldDefinition field)
    {
        if (schema.Mode == CollectionMode.Hybrid && field.Type != FieldType.Json)
        {
            var prefix = field.Name + ".";
            if (InboundRelationConflict(schemas, schema.Name, field.Name, path => path.StartsWith(prefix, StringComparison.Ordinal)) is { } conflict)
            {
                return conflict;
            }
        }

        return SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, [.. schema.Fields, field], schema.Indexes, schema.Relations, schema.Description, schema.SearchUndeclared),
            schemas);
    }

    private static SchemaValidationError? InboundRelationConflict(
        Dictionary<string, CollectionDefinition> schemas, string collection, string fieldName, Func<string, bool> usesField)
    {
        foreach (var other in schemas.Values)
        {
            if (other.Relations.FirstOrDefault(r => r.TargetCollection == collection && usesField(r.TargetField)) is { } inbound)
            {
                return new SchemaValidationError($"Field '{fieldName}' is the target of relation '{other.Name}.{inbound.Name}'.");
            }
        }

        return null;
    }

    internal static ValidateSchemaOutcome ValidateDropField(
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string fieldName)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return new SchemaValidationError("Schemaless collections have no typed fields to drop.");
        }

        var field = schema.Fields.FirstOrDefault(f => string.Equals(f.Name, fieldName, StringComparison.Ordinal));
        if (field is null)
        {
            return new SchemaValidationError($"Field '{fieldName}' does not exist on collection '{schema.Name}'.");
        }

        if (field.Type == FieldType.Ref)
        {
            return new SchemaValidationError($"Field '{fieldName}' is a foreign key; Ref fields cannot be dropped.");
        }

        var nestedPrefix = fieldName + ".";
        bool UsesField(string path) =>
            string.Equals(path, fieldName, StringComparison.Ordinal) || path.StartsWith(nestedPrefix, StringComparison.Ordinal);

        if (schema.Indexes.FirstOrDefault(i => i.Fields.Any(UsesField)) is { } index)
        {
            return new SchemaValidationError($"Field '{fieldName}' is used by index '{index.Name}'; drop the index first.");
        }

        if (schema.Relations.FirstOrDefault(r => UsesField(r.LocalField)) is { } relation)
        {
            return new SchemaValidationError($"Field '{fieldName}' is the local field of relation '{relation.Name}'; drop the relation first.");
        }

        if (InboundRelationConflict(schemas, schema.Name, fieldName, UsesField) is { } conflict)
        {
            return conflict;
        }

        return schema with { Fields = schema.Fields.Where(f => !string.Equals(f.Name, fieldName, StringComparison.Ordinal)).ToArray() };
    }

    internal static ValidateSchemaOutcome ValidateDropRelation(CollectionDefinition schema, string relationName)
    {
        var remaining = schema.Relations.Where(r => !string.Equals(r.Name, relationName, StringComparison.Ordinal)).ToArray();
        return remaining.Length == schema.Relations.Count
            ? new SchemaValidationError($"Relation '{relationName}' does not exist on collection '{schema.Name}'.")
            : schema with { Relations = remaining };
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyDropFieldDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition previous,
        CollectionDefinition updated,
        string fieldName,
        string now,
        CancellationToken cancellationToken)
    {
        var tableName = Identifiers.CollectionTable(updated.Name);
        var table = Identifiers.Quote(tableName);
        var columnName = Identifiers.FieldColumn(fieldName);
        var column = Identifiers.Quote(columnName);
        var uniqueIndex = Identifiers.Quote(Identifiers.UniqueFieldIndexName(updated.Name, fieldName));
        var field = previous.Fields.First(f => string.Equals(f.Name, fieldName, StringComparison.Ordinal));

        var autoIndexes = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT name, sql FROM sqlite_schema WHERE type = 'index' AND tbl_name = @tbl AND substr(name, 1, 8) = 'ts_auto.' AND sql IS NOT NULL;",
            [("@tbl", tableName)],
            static reader => (Name: reader.GetString(0), Sql: reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        var autoToDrop = new HashSet<string>(StringComparer.Ordinal);
        switch (autoIndexes)
        {
            case IReadOnlyList<(string Name, string Sql)> rows:
                for (var i = 0; i < rows.Count; i++)
                {
                    if (rows[i].Sql.Contains(column, StringComparison.Ordinal) || rows[i].Sql.Contains(columnName, StringComparison.Ordinal))
                    {
                        autoToDrop.Add(rows[i].Name);
                    }
                }
                break;
            case SqliteBusy b:
                return b;
            case SqliteStorageFailure f:
                return f;
        }

        foreach (var defIdx in DefaultIndexes.For(previous))
        {
            if (defIdx.Sql.Contains(column, StringComparison.Ordinal) || defIdx.Sql.Contains(columnName, StringComparison.Ordinal))
            {
                autoToDrop.Add(defIdx.Name);
            }
        }

        var steps = new List<Func<ValueTask<SqliteWriteOutcome>>>(autoToDrop.Count + 3);
        foreach (var idxName in autoToDrop)
        {
            var dropSql = DefaultIndexes.DropSql(idxName);
            steps.Add(() => SqliteAdapter.ExecuteAsync(conn, tx, dropSql, [], cancellationToken));
        }

        if (field.Unique)
        {
            steps.Add(() => SqliteAdapter.ExecuteAsync(conn, tx, $"DROP INDEX IF EXISTS {uniqueIndex};", [], cancellationToken));
        }

        steps.Add(() => SqliteAdapter.ExecuteAsync(conn, tx, $"ALTER TABLE {table} DROP COLUMN {column};", [], cancellationToken));
        steps.Add(() => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken));

        var dropped = await RunWriteStepsAsync(steps, 0).ConfigureAwait(false);
        if (dropped is SqliteStorageFailure { Detail: { } detail } && detail.Contains("cannot drop", StringComparison.OrdinalIgnoreCase))
        {
            return new SchemaValidationError($"Field '{fieldName}' cannot be dropped because it is still referenced by a constraint, index, or trigger.");
        }

        if (dropped is not int || !field.Searchable)
        {
            return FromWrite(dropped);
        }

        return FromWrite(await FtsIndex.ReindexAsync(conn, tx, updated, cancellationToken).ConfigureAwait(false));
    }
}
