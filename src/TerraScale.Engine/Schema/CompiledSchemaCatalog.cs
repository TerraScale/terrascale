using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal readonly record struct CascadeChildEdge(string ChildCollection, string SelectChildrenSql);

internal readonly struct SimpleScalarValue(byte kind, long intValue, double doubleValue, string? textValue)
{
    public const byte TextKind = 1;
    public const byte Int64Kind = 2;
    public const byte DoubleKind = 3;

    public readonly byte Kind = kind;
    public readonly long IntValue = intValue;
    public readonly double DoubleValue = doubleValue;
    public readonly string? TextValue = textValue;

    public static bool TryFromJson(JsonElement? maybeValue, out SimpleScalarValue value)
    {
        if (maybeValue is { } elem)
        {
            if (elem.ValueKind == JsonValueKind.String)
            {
                value = new SimpleScalarValue(TextKind, 0, 0, elem.GetString() ?? string.Empty);
                return true;
            }
            if (elem.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = new SimpleScalarValue(Int64Kind, elem.ValueKind == JsonValueKind.True ? 1L : 0L, 0, null);
                return true;
            }
            if (elem.ValueKind == JsonValueKind.Number)
            {
                if (elem.TryGetInt64(out var intVal))
                {
                    value = new SimpleScalarValue(Int64Kind, intVal, 0, null);
                    return true;
                }
                if (elem.TryGetDouble(out var doubleVal) && double.IsFinite(doubleVal))
                {
                    value = new SimpleScalarValue(DoubleKind, 0, doubleVal, null);
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}

internal readonly struct CompiledFieldReadSpec(FieldType type, bool required, JsonEncodedText encodedName, byte[] keyPrefixUtf8)
{
    public readonly FieldType Type = type;
    public readonly bool Required = required;
    public readonly JsonEncodedText EncodedName = encodedName;
    public readonly byte[] KeyPrefixUtf8 = keyPrefixUtf8;
}

internal readonly record struct SimpleQueryPlanKey(int Field0, int Field1, int Field2, int Field3, int Sort0, int Sort1, uint Flags);

internal sealed class CompiledSimpleQueryPlan(
    string sql, SortKey[] keys, int keyOrdinal, int keyCount, int[]? keyColumnOrdinals,
    string sortFingerprint, byte[] cursorPrefixUtf8, int paramCount, int limitParamIndex, int offsetParamIndex)
{
    public string Sql { get; } = sql;
    public SortKey[] Keys { get; } = keys;
    public int KeyOrdinal { get; } = keyOrdinal;
    public int KeyCount { get; } = keyCount;
    public int[]? KeyColumnOrdinals { get; } = keyColumnOrdinals;
    public string SortFingerprint { get; } = sortFingerprint;
    public byte[] CursorPrefixUtf8 { get; } = cursorPrefixUtf8;
    public int ParamCount { get; } = paramCount;
    public int LimitParamIndex { get; } = limitParamIndex;
    public int OffsetParamIndex { get; } = offsetParamIndex;
}

internal sealed class CompiledCollection
{
    private const int MaxSimpleQueryPlans = 128;

    private sealed class CachedSimpleEntry(SimpleQueryPlanKey key, CompiledSimpleQueryPlan plan)
    {
        public readonly SimpleQueryPlanKey Key = key;
        public readonly CompiledSimpleQueryPlan Plan = plan;
    }

    private readonly ConcurrentDictionary<SimpleQueryPlanKey, CompiledSimpleQueryPlan> _simpleQueryPlans = new();
    private CachedSimpleEntry? _lastSimple;
    public CollectionDefinition Schema { get; }
    public string QuotedTable { get; }
    public string QuotedFtsTable { get; }
    public Dictionary<string, FieldDefinition> FieldMap { get; }
    public Dictionary<string, int> FieldIndexMap { get; }
    public string[] QuotedFieldColumns { get; }
    public JsonEncodedText[] EncodedFieldNames { get; }
    public CompiledFieldReadSpec[] FieldReadSpecs { get; }
    public string[] ParamNames { get; }
    public object?[] DefaultValues { get; }
    public bool[] HasDefault { get; }
    public JsonElement[] DefaultElements { get; }
    public bool HasSearchableFields { get; }
    public bool HasRealFields { get; }
    public bool HasUniqueGroups { get; }
    public bool HasRefFields { get; }
    public string ReturningColumns { get; }
    public string InsertReturningPositionalSql { get; }
    public string UpdateReturningPositionalSql { get; }
    public string SelectColumnsT0 { get; }
    public int SelectColumnCount { get; }
    public string SelectByIdSql { get; }
    public string SelectByIdPositionalSql { get; }
    public string InsertReturningRowidSql { get; }
    public string InsertPositionalSql { get; }
    public string UpdateReturningRowidSql { get; }
    public string UpdatePositionalSql { get; }
    public string UpdateReturningRowidPositionalSql { get; }
    public string DeleteByIdSql { get; }
    public string DeleteByIdPositionalSql { get; }
    public string DeleteReturningRowidSql { get; }
    public string DeleteReturningRowidPositionalSql { get; }
    public string LookupRowidSql { get; }
    public string SelectCreatedAtPositionalSql { get; }
    public string SelectVersionAndRowidPositionalSql { get; }
    public string FtsDeleteRowidSql { get; }
    public string FtsDeletePositionalSql { get; }
    public string FtsUpsertSql { get; }
    public string FtsUpsertPositionalSql { get; }
    public string SearchNoWherePositionalSql { get; }
    public string SearchNoWhereZeroOffsetPositionalSql { get; }
    public string? ExportSelectSqlExpr { get; }
    public bool ExportHasExtraColumn { get; }
    public IReadOnlyList<CascadeChildEdge> CascadeChildren { get; }
    public bool HasCascadeChildren => CascadeChildren.Count > 0;

    public CompiledCollection(CollectionDefinition schema, IReadOnlyList<CascadeChildEdge> cascadeChildren)
    {
        Schema = schema;
        CascadeChildren = cascadeChildren;
        QuotedTable = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        QuotedFtsTable = Identifiers.Quote(Identifiers.FtsTable(schema.Name));

        var fieldCount = schema.Fields.Count;
        FieldMap = new Dictionary<string, FieldDefinition>(fieldCount, StringComparer.Ordinal);
        FieldIndexMap = new Dictionary<string, int>(fieldCount, StringComparer.Ordinal);
        QuotedFieldColumns = new string[fieldCount];
        EncodedFieldNames = new JsonEncodedText[fieldCount];
        FieldReadSpecs = new CompiledFieldReadSpec[fieldCount];
        ParamNames = new string[fieldCount];
        DefaultValues = new object?[fieldCount];
        HasDefault = new bool[fieldCount];
        DefaultElements = new JsonElement[fieldCount];

        var hasSearchable = schema.Mode != CollectionMode.Schema;
        for (var i = 0; i < fieldCount; i++)
        {
            var field = schema.Fields[i];
            FieldMap[field.Name] = field;
            FieldIndexMap[field.Name] = i;
            QuotedFieldColumns[i] = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            var encodedName = JsonEncodedText.Encode(field.Name);
            EncodedFieldNames[i] = encodedName;
            var nameBytes = encodedName.EncodedUtf8Bytes;
            var keyPrefix = new byte[nameBytes.Length + (i == 0 ? 3 : 4)];
            var p = 0;
            if (i > 0)
            {
                keyPrefix[p++] = (byte)',';
            }
            keyPrefix[p++] = (byte)'"';
            nameBytes.CopyTo(keyPrefix.AsSpan(p));
            p += nameBytes.Length;
            keyPrefix[p++] = (byte)'"';
            keyPrefix[p] = (byte)':';
            FieldReadSpecs[i] = new CompiledFieldReadSpec(field.Type, field.Required, encodedName, keyPrefix);
            ParamNames[i] = $"@c{i}";
            if (field.Searchable)
            {
                hasSearchable = true;
            }

            if (field.DefaultValue is not null)
            {
                var coerced = SchemaCompiler.CoerceDefault(field);
                if (coerced is DefaultLiteral literal)
                {
                    HasDefault[i] = true;
                    DefaultValues[i] = literal.Value;
                    DefaultElements[i] = MaterializeDefaultElement(field.Type, literal.Value);
                }
            }
            else
            {
                DefaultElements[i] = EngineJson.NullElement;
            }
        }

        HasSearchableFields = hasSearchable;
        HasRealFields = ContainsRealField(schema.Fields);
        HasUniqueGroups = OpLogApplier.HasUniqueGroups(schema);
        HasRefFields = ContainsRefField(schema.Fields);
        SelectColumnsT0 = DocumentCodec.BuildSelectColumns(schema, "t0");
        ReturningColumns = DocumentCodec.BuildReturningColumns(schema);
        SelectColumnCount = DocumentCodec.SelectColumnCount(schema);
        SelectByIdSql = $"SELECT {SelectColumnsT0} FROM {QuotedTable} t0 WHERE t0.id = @id LIMIT 1;";
        SelectByIdPositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;";
        InsertReturningRowidSql = BuildInsertSql(schema, QuotedTable, QuotedFieldColumns, ParamNames);
        InsertPositionalSql = BuildInsertPositionalSql(schema, QuotedTable, QuotedFieldColumns);
        InsertReturningPositionalSql = InsertPositionalSql[..^1] + $" RETURNING {ReturningColumns}, rowid;";
        UpdateReturningRowidSql = BuildUpdateSql(schema, QuotedTable, QuotedFieldColumns, ParamNames);
        UpdatePositionalSql = BuildUpdatePositionalSql(schema, QuotedTable, QuotedFieldColumns);
        UpdateReturningRowidPositionalSql = UpdatePositionalSql[..^1] + " RETURNING rowid;";
        UpdateReturningPositionalSql = UpdatePositionalSql[..^1] + $" RETURNING {ReturningColumns}, rowid;";
        DeleteByIdSql = $"DELETE FROM {QuotedTable} WHERE id = @id;";
        DeleteByIdPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1;";
        DeleteReturningRowidSql = $"DELETE FROM {QuotedTable} WHERE id = @id RETURNING rowid;";
        DeleteReturningRowidPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1 RETURNING rowid;";
        LookupRowidSql = $"SELECT rowid FROM {QuotedTable} WHERE id = @id LIMIT 1;";
        SelectCreatedAtPositionalSql = $"SELECT _created_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        SelectVersionAndRowidPositionalSql = $"SELECT _updated_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        FtsDeleteRowidSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = @rowid;";
        FtsDeletePositionalSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = ?1;";
        FtsUpsertSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (@rowid, @id, @content);";
        FtsUpsertPositionalSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (?1, ?2, ?3);";
        SearchNoWherePositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedFtsTable} f INNER JOIN {QuotedTable} t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE {QuotedFtsTable} MATCH ?1 ORDER BY f.rank ASC LIMIT ?2 OFFSET ?3;";
        SearchNoWhereZeroOffsetPositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedFtsTable} f INNER JOIN {QuotedTable} t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE {QuotedFtsTable} MATCH ?1 ORDER BY f.rank ASC LIMIT ?2;";
        ExportSelectSqlExpr = BuildExportSelectSqlExpr(schema, QuotedFieldColumns, HasRealFields);
        ExportHasExtraColumn = schema.Mode == CollectionMode.Hybrid;
    }

    public bool TryMatchSimpleQuery(
        QueryRequest request,
        [NotNullWhen(true)] out CompiledSimpleQueryPlan? plan,
        out int filterCount,
        out SimpleScalarValue v0,
        out SimpleScalarValue v1,
        out SimpleScalarValue v2,
        out SimpleScalarValue v3)
    {
        plan = null;
        filterCount = 0;
        v0 = v1 = v2 = v3 = default;
        int f0 = 0, f1 = 0, f2 = 0, f3 = 0;
        uint op0 = 0, op1 = 0, op2 = 0, op3 = 0;

        if (request.Where is { } where)
        {
            if (where.Op == FilterOperator.And)
            {
                if (where.Children is { Count: > 0 } children)
                {
                    if (children.Count > 4)
                    {
                        return false;
                    }
                    filterCount = children.Count;
                    if (!TryMatchSimpleLeaf(children[0], out f0, out op0, out v0)
                        || (filterCount > 1 && !TryMatchSimpleLeaf(children[1], out f1, out op1, out v1))
                        || (filterCount > 2 && !TryMatchSimpleLeaf(children[2], out f2, out op2, out v2))
                        || (filterCount > 3 && !TryMatchSimpleLeaf(children[3], out f3, out op3, out v3)))
                    {
                        return false;
                    }
                }
            }
            else
            {
                filterCount = 1;
                if (!TryMatchSimpleLeaf(where, out f0, out op0, out v0))
                {
                    return false;
                }
            }
        }

        int s0 = 0, s1 = 0, sortCount = 0;
        bool sort0Desc = false, sort1Desc = false;
        if (request.Sort is { Count: > 0 } sorts)
        {
            if (sorts.Count > 2)
            {
                return false;
            }
            sortCount = sorts.Count;
            if (!TryMatchSimpleSort(sorts[0], out s0, out sort0Desc)
                || (sortCount > 1 && !TryMatchSimpleSort(sorts[1], out s1, out sort1Desc)))
            {
                return false;
            }
        }

        var flags = (uint)filterCount
            | ((uint)sortCount << 3)
            | ((request.Offset == 0 ? 1u : 0u) << 5)
            | (op0 << 6) | (op1 << 9) | (op2 << 12) | (op3 << 15)
            | ((sort0Desc ? 1u : 0u) << 18) | ((sort1Desc ? 1u : 0u) << 19);
        var key = new SimpleQueryPlanKey(f0, f1, f2, f3, s0, s1, flags);
        plan = GetOrCreateSimpleQueryPlan(key);
        return true;
    }

    private CompiledSimpleQueryPlan GetOrCreateSimpleQueryPlan(SimpleQueryPlanKey key)
    {
        if (Volatile.Read(ref _lastSimple) is { } last && last.Key == key) { return last.Plan; }
        if (_simpleQueryPlans.TryGetValue(key, out var cached))
        {
            Volatile.Write(ref _lastSimple, new CachedSimpleEntry(key, cached));
            return cached;
        }
        var built = BuildSimpleQueryPlan(key);
        var plan = _simpleQueryPlans.Count < MaxSimpleQueryPlans ? _simpleQueryPlans.GetOrAdd(key, built) : built;
        Volatile.Write(ref _lastSimple, new CachedSimpleEntry(key, plan));
        return plan;
    }

    private CompiledSimpleQueryPlan BuildSimpleQueryPlan(SimpleQueryPlanKey key)
    {
        var filterCount = (int)(key.Flags & 0x7u);
        var sortCount = (int)((key.Flags >> 3) & 0x3u);
        var zeroOffset = ((key.Flags >> 5) & 0x1u) != 0;
        var sort0Desc = ((key.Flags >> 18) & 0x1u) != 0;
        var sort1Desc = ((key.Flags >> 19) & 0x1u) != 0;
        var reuse = Schema.Mode != CollectionMode.Schemaless;

        SortKey[] keys;
        int[]? keyColumnOrdinals;
        if (sortCount == 0)
        {
            keys = [new SortKey("id", "t0.id", Descending: false)];
            keyColumnOrdinals = reuse ? [0] : null;
        }
        else if (sortCount == 1)
        {
            var k0 = ResolveSortKey(key.Sort0, sort0Desc);
            keys = key.Sort0 == -1 ? [k0] : [k0, new SortKey("id", "t0.id", Descending: sort0Desc)];
            keyColumnOrdinals = reuse ? (key.Sort0 == -1 ? [0] : [ResolveSortOrdinal(key.Sort0), 0]) : null;
        }
        else
        {
            var k0 = ResolveSortKey(key.Sort0, sort0Desc);
            var k1 = ResolveSortKey(key.Sort1, sort1Desc);
            var hasId = key.Sort0 == -1 || key.Sort1 == -1;
            keys = hasId ? [k0, k1] : [k0, k1, new SortKey("id", "t0.id", Descending: sort1Desc)];
            keyColumnOrdinals = reuse
                ? (hasId ? [ResolveSortOrdinal(key.Sort0), ResolveSortOrdinal(key.Sort1)] : [ResolveSortOrdinal(key.Sort0), ResolveSortOrdinal(key.Sort1), 0])
                : null;
        }

        var sb = new StringBuilder(256);
        sb.Append("SELECT ").Append(SelectColumnsT0);
        if (keyColumnOrdinals is null)
        {
            for (var i = 0; i < keys.Length; i++) { sb.Append(", ").Append(keys[i].Sql); }
        }
        sb.Append(" FROM ").Append(QuotedTable).Append(" t0");
        if (filterCount > 0)
        {
            sb.Append(" WHERE ");
            AppendSimplePredicate(sb, key.Field0, (key.Flags >> 6) & 0x7u, 1);
            if (filterCount > 1) { sb.Append(" AND "); AppendSimplePredicate(sb, key.Field1, (key.Flags >> 9) & 0x7u, 2); }
            if (filterCount > 2) { sb.Append(" AND "); AppendSimplePredicate(sb, key.Field2, (key.Flags >> 12) & 0x7u, 3); }
            if (filterCount > 3) { sb.Append(" AND "); AppendSimplePredicate(sb, key.Field3, (key.Flags >> 15) & 0x7u, 4); }
        }
        sb.Append(" ORDER BY ");
        for (var i = 0; i < keys.Length; i++)
        {
            if (i > 0) { sb.Append(", "); }
            sb.Append(keys[i].Sql).Append(keys[i].Descending ? " DESC" : " ASC");
        }
        var limitParamIndex = filterCount + 1;
        var offsetParamIndex = zeroOffset ? 0 : filterCount + 2;
        sb.Append(" LIMIT ?").Append(limitParamIndex);
        if (!zeroOffset) { sb.Append(" OFFSET ?").Append(offsetParamIndex); }
        sb.Append(';');
        var sortFingerprint = ComputeSortFingerprint(keys);
        var encodedFingerprint = JsonEncodedText.Encode(sortFingerprint).EncodedUtf8Bytes;
        var cursorPrefix = new byte[encodedFingerprint.Length + 13];
        "{\"s\":\""u8.CopyTo(cursorPrefix);
        encodedFingerprint.CopyTo(cursorPrefix.AsSpan(6));
        "\",\"v\":["u8.CopyTo(cursorPrefix.AsSpan(6 + encodedFingerprint.Length));
        return new CompiledSimpleQueryPlan(
            sb.ToString(), keys, SelectColumnCount, keys.Length, keyColumnOrdinals,
            sortFingerprint, cursorPrefix, zeroOffset ? limitParamIndex : offsetParamIndex, limitParamIndex, offsetParamIndex);
    }

    private static int ResolveSortOrdinal(int fieldIdx) => fieldIdx switch
    {
        -1 => 0, -2 => 1, -3 => 2, _ => 3 + fieldIdx,
    };

    private static string ComputeSortFingerprint(SortKey[] keys)
    {
        if (keys.Length == 1) { return string.Concat(keys[0].Field, keys[0].Descending ? ":d;" : ":a;"); }
        if (keys.Length == 2) { return string.Concat(keys[0].Field, keys[0].Descending ? ":d;" : ":a;", keys[1].Field, keys[1].Descending ? ":d;" : ":a;"); }
        var sb = new StringBuilder();
        for (var i = 0; i < keys.Length; i++) { sb.Append(keys[i].Field).Append(keys[i].Descending ? ":d;" : ":a;"); }
        return sb.ToString();
    }

    private SortKey ResolveSortKey(int fieldIdx, bool descending) => fieldIdx switch
    {
        -1 => new SortKey("id", "t0.id", descending),
        -2 => new SortKey("createdAt", "t0._created_at", descending),
        -3 => new SortKey("updatedAt", "t0._updated_at", descending),
        _ => new SortKey(Schema.Fields[fieldIdx].Name, string.Concat("t0.", QuotedFieldColumns[fieldIdx]), descending),
    };

    private void AppendSimplePredicate(StringBuilder sb, int fieldIdx, uint opCode, int paramIdx)
    {
        var col = fieldIdx == -1 ? "t0.id" : string.Concat("t0.", QuotedFieldColumns[fieldIdx]);
        switch (opCode)
        {
            case 0: sb.Append(col).Append(" = ?").Append(paramIdx); break;
            case 1: sb.Append('(').Append(col).Append(" IS NULL OR ").Append(col).Append(" <> ?").Append(paramIdx).Append(')'); break;
            case 2: sb.Append(col).Append(" > ?").Append(paramIdx); break;
            case 3: sb.Append(col).Append(" >= ?").Append(paramIdx); break;
            case 4: sb.Append(col).Append(" < ?").Append(paramIdx); break;
            default: sb.Append(col).Append(" <= ?").Append(paramIdx); break;
        }
    }

    private bool TryMatchSimpleLeaf(FilterNode? node, out int fieldIdx, out uint opCode, out SimpleScalarValue scalar)
    {
        fieldIdx = 0;
        opCode = 0;
        scalar = default;
        if (node is null || !TryEncodeComparisonOp(node.Op, out opCode) || !TryResolveSimpleFilterField(node.Field, out fieldIdx))
        {
            return false;
        }
        return SimpleScalarValue.TryFromJson(node.Value, out scalar);
    }

    private bool TryMatchSimpleSort(SortSpec? sort, out int fieldIdx, out bool descending)
    {
        fieldIdx = 0;
        descending = false;
        if (sort is null || !Enum.IsDefined(sort.Direction) || !TryResolveSimpleSortField(sort.Field, out fieldIdx))
        {
            return false;
        }
        descending = sort.Direction == SortDirection.Desc;
        return true;
    }

    private bool TryResolveSimpleFilterField(string? field, out int fieldIdx)
    {
        if (!string.IsNullOrEmpty(field))
        {
            if (string.Equals(field, "id", StringComparison.Ordinal)) { fieldIdx = -1; return true; }
            if (FieldIndexMap.TryGetValue(field, out var idx) && Schema.Fields[idx].Type is not (FieldType.DateTime or FieldType.Json))
            {
                fieldIdx = idx;
                return true;
            }
        }
        fieldIdx = 0;
        return false;
    }

    private bool TryResolveSimpleSortField(string? field, out int fieldIdx)
    {
        if (!string.IsNullOrEmpty(field))
        {
            if (string.Equals(field, "id", StringComparison.Ordinal)) { fieldIdx = -1; return true; }
            if (string.Equals(field, "createdAt", StringComparison.Ordinal)) { fieldIdx = -2; return true; }
            if (string.Equals(field, "updatedAt", StringComparison.Ordinal)) { fieldIdx = -3; return true; }
            if (FieldIndexMap.TryGetValue(field, out var idx)) { fieldIdx = idx; return true; }
        }
        fieldIdx = 0;
        return false;
    }

    private static bool TryEncodeComparisonOp(FilterOperator op, out uint code)
    {
        code = op switch
        {
            FilterOperator.Eq => 0u,
            FilterOperator.Neq => 1u,
            FilterOperator.Gt => 2u,
            FilterOperator.Gte => 3u,
            FilterOperator.Lt => 4u,
            FilterOperator.Lte => 5u,
            _ => 99u,
        };
        return code <= 5u;
    }

    internal const int MaxSqlJsonObjectFields = 60;

    internal static bool ContainsRealField(IReadOnlyList<FieldDefinition> fields) => ContainsFieldType(fields, FieldType.Real);

    internal static bool ContainsRefField(IReadOnlyList<FieldDefinition> fields) => ContainsFieldType(fields, FieldType.Ref);

    private static bool ContainsFieldType(IReadOnlyList<FieldDefinition> fields, FieldType type)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i].Type == type) { return true; }
        }
        return false;
    }

    internal static string? BuildExportSelectSqlExpr(CollectionDefinition schema, string[] quotedFieldColumns, bool hasRealFields)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var schemaless = new StringBuilder(256);
            AppendExportRowHeader(schemaless);
            schemaless.Append("CASE WHEN json_valid(t0._data) AND json_type(t0._data) = 'object' THEN json(t0._data) ELSE json('{}') END)");
            return schemaless.ToString();
        }

        if (schema.Fields.Count > MaxSqlJsonObjectFields || hasRealFields)
        {
            return null;
        }

        var sb = new StringBuilder(256);
        AppendExportRowHeader(sb);
        AppendJsonObjectFieldsSql(sb, schema.Fields, quotedFieldColumns);
        sb.Append(')');
        if (schema.Mode == CollectionMode.Hybrid)
        {
            AppendExportExtraColumn(sb);
        }

        return sb.ToString();
    }

    internal static void AppendExportRowHeader(StringBuilder sb)
    {
        sb.Append("json_object('id', t0.id, 'createdAt', ");
        AppendExportTimestampSql(sb, "t0._created_at");
        sb.Append(", 'updatedAt', ");
        AppendExportTimestampSql(sb, "t0._updated_at");
        sb.Append(", 'data', ");
    }

    internal static void AppendExportTimestampSql(StringBuilder sb, string column)
    {
        sb.Append("CASE WHEN substr(").Append(column).Append(", -1) <> 'Z' THEN ").Append(column)
          .Append(" WHEN instr(").Append(column).Append(", '.') = 0 THEN substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1) || '+00:00'")
          .Append(" ELSE rtrim(rtrim(substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1), '0'), '.') || '+00:00' END");
    }

    internal static void AppendExportExtraColumn(StringBuilder sb) =>
        sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE t0._extra END");

    internal static void AppendJsonObjectFieldsSql(StringBuilder sb, IReadOnlyList<FieldDefinition> fields, string[]? quotedFieldColumns)
    {
        if (fields.Count == 0)
        {
            sb.Append("json('{}')");
            return;
        }

        sb.Append("json_object(");
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var field = fields[i];
            var col = quotedFieldColumns is not null ? quotedFieldColumns[i] : Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            sb.Append('\'').Append(field.Name).Append("', ");
            AppendFieldJsonExpr(sb, field.Type, col);
        }
        sb.Append(')');
    }

    internal static void AppendFieldJsonExpr(StringBuilder sb, FieldType type, string quotedColumn)
    {
        switch (type)
        {
            case FieldType.Bool:
                sb.Append("CASE WHEN t0.").Append(quotedColumn).Append(" IS NULL THEN NULL WHEN t0.").Append(quotedColumn).Append(" != 0 THEN json('true') ELSE json('false') END");
                break;
            case FieldType.Json:
                sb.Append("CASE WHEN t0.").Append(quotedColumn).Append(" IS NULL THEN NULL WHEN json_valid(t0.").Append(quotedColumn).Append(") THEN json(t0.").Append(quotedColumn).Append(") ELSE t0.").Append(quotedColumn).Append(" END");
                break;
            default:
                sb.Append("t0.").Append(quotedColumn);
                break;
        }
    }

    private static JsonElement MaterializeDefaultElement(FieldType type, object? value)
    {
        if (value is null)
        {
            return EngineJson.NullElement;
        }

        if (type == FieldType.Bool)
        {
            return value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
        }

        if (type == FieldType.Json && value is string raw)
        {
            return EngineJson.ParseElement(raw) switch
            {
                JsonElement elem => EngineJson.CloneNormalized(elem),
                JsonParseFailed => EngineJson.ToElement(raw),
            };
        }

        return EngineJson.ToElement(value);
    }

    private static string BuildInsertSql(CollectionDefinition schema, string quotedTable, string[] quotedFieldColumns, string[] paramNames)
    {
        var cols = new StringBuilder("id, _created_at, _updated_at");
        var vals = new StringBuilder("@id, @created, @updated");
        if (schema.Mode == CollectionMode.Schemaless) { cols.Append(", _data"); vals.Append(", @data"); }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++) { cols.Append(", ").Append(quotedFieldColumns[i]); vals.Append(", ").Append(paramNames[i]); }
            if (schema.Mode == CollectionMode.Hybrid) { cols.Append(", _extra"); vals.Append(", @extra"); }
        }
        return $"INSERT INTO {quotedTable} ({cols}) VALUES ({vals}) RETURNING rowid;";
    }

    private static string BuildUpdateSql(CollectionDefinition schema, string quotedTable, string[] quotedFieldColumns, string[] paramNames)
    {
        var sets = new StringBuilder("_updated_at = @updated");
        if (schema.Mode == CollectionMode.Schemaless) { sets.Append(", _data = @data"); }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++) { sets.Append(", ").Append(quotedFieldColumns[i]).Append(" = ").Append(paramNames[i]); }
            if (schema.Mode == CollectionMode.Hybrid) { sets.Append(", _extra = @extra"); }
        }
        return $"UPDATE {quotedTable} SET {sets} WHERE id = @id RETURNING rowid;";
    }

    private static string BuildInsertPositionalSql(CollectionDefinition schema, string quotedTable, string[] quotedFieldColumns)
    {
        var cols = new StringBuilder("id, _created_at, _updated_at");
        var vals = new StringBuilder("?1, ?2, ?3");
        var nextParam = 4;
        if (schema.Mode == CollectionMode.Schemaless) { cols.Append(", _data"); vals.Append(", ?4"); }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++) { cols.Append(", ").Append(quotedFieldColumns[i]); vals.Append(", ?").Append(nextParam++); }
            if (schema.Mode == CollectionMode.Hybrid) { cols.Append(", _extra"); vals.Append(", ?").Append(nextParam); }
        }
        return $"INSERT INTO {quotedTable} ({cols}) VALUES ({vals});";
    }

    private static string BuildUpdatePositionalSql(CollectionDefinition schema, string quotedTable, string[] quotedFieldColumns)
    {
        var sets = new StringBuilder("_updated_at = ?2");
        var nextParam = 3;
        if (schema.Mode == CollectionMode.Schemaless) { sets.Append(", _data = ?3"); }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++) { sets.Append(", ").Append(quotedFieldColumns[i]).Append(" = ?").Append(nextParam++); }
            if (schema.Mode == CollectionMode.Hybrid) { sets.Append(", _extra = ?").Append(nextParam); }
        }
        return $"UPDATE {quotedTable} SET {sets} WHERE id = ?1;";
    }
}

internal sealed class CompiledSchemaCatalog(Dictionary<string, CollectionDefinition> schemas, Dictionary<string, CompiledCollection> collections)
{
    public Dictionary<string, CollectionDefinition> Schemas { get; } = schemas;
    public Dictionary<string, CompiledCollection> Collections { get; } = collections;

    public bool TryGetCollection(string name, [NotNullWhen(true)] out CompiledCollection? collection) =>
        Collections.TryGetValue(name, out collection);

    public static CompiledSchemaCatalog Build(Dictionary<string, CollectionDefinition> schemas)
    {
        var cascades = new Dictionary<string, List<CascadeChildEdge>>(StringComparer.Ordinal);
        foreach (var child in schemas.Values)
        {
            for (var i = 0; i < child.Fields.Count; i++)
            {
                var field = child.Fields[i];
                if (field.Type != FieldType.Ref
                    || field.OnDelete != OnDeleteAction.Cascade
                    || field.RefCollection is not { } parentName)
                {
                    continue;
                }

                if (!cascades.TryGetValue(parentName, out var list))
                {
                    list = [];
                    cascades[parentName] = list;
                }

                var childTable = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
                var childColumn = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
                list.Add(new CascadeChildEdge(child.Name, $"SELECT id FROM {childTable} WHERE {childColumn} = @parent;"));
            }
        }

        var compiled = new Dictionary<string, CompiledCollection>(schemas.Count, StringComparer.Ordinal);
        foreach (var kvp in schemas)
        {
            IReadOnlyList<CascadeChildEdge> edges = cascades.TryGetValue(kvp.Key, out var list) ? list : [];
            compiled[kvp.Key] = new CompiledCollection(kvp.Value, edges);
        }

        return new CompiledSchemaCatalog(schemas, compiled);
    }
}
