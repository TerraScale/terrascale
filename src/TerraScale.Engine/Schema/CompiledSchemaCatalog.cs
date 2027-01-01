using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal readonly struct SimpleScalarValue(byte kind, long intValue, double doubleValue, JsonElement jsonValue = default)
{
    public const byte NullKind = 0;
    public const byte TextKind = 1;
    public const byte Int64Kind = 2;
    public const byte DoubleKind = 3;
    public const byte BoolKind = 4;

    public readonly byte Kind = kind;
    public readonly long IntValue = intValue;
    public readonly double DoubleValue = doubleValue;
    public readonly JsonElement JsonValue = jsonValue;

    public string? TextValue => Kind == TextKind ? JsonValue.GetString() ?? string.Empty : null;

    public static bool TryFromJson(JsonElement? maybeValue, out SimpleScalarValue value)
    {
        if (maybeValue is { } elem)
        {
            if (elem.ValueKind == JsonValueKind.String) { value = new SimpleScalarValue(TextKind, 0, 0, elem); return true; }
            if (elem.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = new SimpleScalarValue(Int64Kind, elem.ValueKind == JsonValueKind.True ? 1L : 0L, 0); return true; }
            if (elem.ValueKind == JsonValueKind.Number)
            {
                if (elem.TryGetInt64(out var intVal)) { value = new SimpleScalarValue(Int64Kind, intVal, 0); return true; }
                if (elem.TryGetDouble(out var doubleVal) && double.IsFinite(doubleVal)) { value = new SimpleScalarValue(DoubleKind, 0, doubleVal); return true; }
            }
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BindNative(nint pStmt, int paramIndex, Span<byte> scratch, ref int scratchOffset)
    {
        if (Kind == TextKind)
        {
            var raw = JsonMarshal.GetRawUtf8Value(JsonValue);
            if (raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"')
            {
                var inner = raw[1..^1];
                if (!inner.Contains((byte)'\\'))
                {
                    if (inner.Length <= scratch.Length - scratchOffset) { var dest = scratch.Slice(scratchOffset, inner.Length); inner.CopyTo(dest); scratchOffset += inner.Length; _ = NativeSqlite.BindUtf8Static(pStmt, paramIndex, dest); return; }
                    _ = NativeSqlite.BindUtf8(pStmt, paramIndex, inner); return;
                }
            }
            _ = NativeSqlite.BindText(pStmt, paramIndex, JsonValue.GetString() ?? string.Empty);
        }
        else if (Kind == Int64Kind) { _ = NativeSqlite.BindInt64(pStmt, paramIndex, IntValue); }
        else if (Kind == DoubleKind) { _ = NativeSqlite.BindDouble(pStmt, paramIndex, DoubleValue); }
        else if (Kind == BoolKind) { _ = NativeSqlite.BindInt64(pStmt, paramIndex, IntValue != 0 ? 1L : 0L); }
        else { _ = NativeSqlite.BindNull(pStmt, paramIndex); }
    }
}

internal readonly struct CompiledFieldReadSpec(FieldType type, bool required, JsonEncodedText encodedName, byte[] keyPrefixUtf8)
{
    public readonly FieldType Type = type;
    public readonly bool Required = required;
    public readonly JsonEncodedText EncodedName = encodedName;
    public readonly byte[] KeyPrefixUtf8 = keyPrefixUtf8;
}

internal readonly record struct SimpleQueryPlanKey(int Field0, int Field1, int Field2, int Field3, int Sort0, int Sort1, uint Flags, bool IncludeTotal);

internal sealed class CompiledSimpleQueryPlan(
    SimpleQueryPlanKey key, string sql, SortKey[] keys, int keyOrdinal, int keyCount, int[]? keyColumnOrdinals,
    byte[] cursorPrefixUtf8, int limitParamIndex, int offsetParamIndex)
{
    internal SimpleQueryPlanKey Key { get; } = key;
    public string Sql { get; } = sql;
    public SortKey[] Keys { get; } = keys;
    public int KeyOrdinal { get; } = keyOrdinal;
    public int KeyCount { get; } = keyCount;
    public int[]? KeyColumnOrdinals { get; } = keyColumnOrdinals;
    public int? TotalOrdinal { get; } = key.IncludeTotal ? keyOrdinal + (keyColumnOrdinals is null ? keyCount : 0) : null;
    public byte[] CursorPrefixUtf8 { get; } = cursorPrefixUtf8;
    public int LimitParamIndex { get; } = limitParamIndex;
    public int OffsetParamIndex { get; } = offsetParamIndex;
}

internal readonly record struct SimpleAggregateFilterKey(int Count, int F0, int F1, int F2, int F3, uint OpFlags);

internal sealed class CompiledSimpleAggregatePlan(
    string sql, string[] outputNames, byte[][] keyPrefixesUtf8, bool[] isBool, string[] groupBy, AggregateMetric[] metrics, SimpleAggregateFilterKey filterKey)
{
    private readonly string[] _groupBy = groupBy;
    private readonly AggregateMetric[] _metrics = metrics;
    private readonly SimpleAggregateFilterKey _filterKey = filterKey;
    private readonly bool _isDefaultCount = metrics.Length == 1
        && metrics[0].Function == AggregateFunction.Count
        && metrics[0].Field is null
        && string.Equals(metrics[0].As, "count", StringComparison.Ordinal);

    public string Sql { get; } = sql;
    public string[] OutputNames { get; } = outputNames;
    public byte[][] KeyPrefixesUtf8 { get; } = keyPrefixesUtf8;
    public bool[] IsBool { get; } = isBool;

    internal bool Matches(IReadOnlyList<string>? groupBy, IReadOnlyList<AggregateMetric>? metrics, in SimpleAggregateFilterKey filterKey)
    {
        if (_filterKey != filterKey) { return false; }
        var gCount = groupBy?.Count ?? 0;
        if (gCount != _groupBy.Length) { return false; }
        for (var i = 0; i < gCount; i++) { if (!string.Equals(groupBy![i], _groupBy[i], StringComparison.Ordinal)) { return false; } }
        if (metrics is null || metrics.Count == 0) { return _isDefaultCount; }
        if (metrics.Count != _metrics.Length) { return false; }
        for (var i = 0; i < metrics.Count; i++)
        {
            var m = metrics[i];
            var c = _metrics[i];
            if (m is null || m.Function != c.Function || !string.Equals(m.As, c.As, StringComparison.Ordinal)) { return false; }
            if (m.Function == AggregateFunction.Count && c.Field is null) { if (!string.IsNullOrEmpty(m.Field)) { return false; } }
            else if (!string.Equals(m.Field, c.Field, StringComparison.Ordinal)) { return false; }
        }
        return true;
    }
}

internal sealed class CompiledCollection
{
    private const int MaxSimpleQueryPlans = 128;
    private const int MaxSimpleAggregatePlans = 32;
    private const int MaxSimpleAggregateGroupBy = 4;
    private const int MaxSimpleAggregateMetrics = 8;
    private const int LinearUtf8FieldLookupThreshold = 16;

    private static readonly AggregateMetric DefaultCountMetric = new("count", AggregateFunction.Count);

    private readonly ConcurrentDictionary<SimpleQueryPlanKey, CompiledSimpleQueryPlan> _simpleQueryPlans = new();
    private CompiledSimpleQueryPlan? _lastSimple;
    internal CompiledDocumentProjection? LastDocumentProjection;
    internal CompiledDocumentProjection?[]? RecentDocumentProjections;
    internal int NextDocumentProjection;
    private readonly Lock _simpleAggregateLock = new();
    private CompiledSimpleAggregatePlan[] _simpleAggregatePlans = [];
    private CompiledSimpleAggregatePlan? _lastSimpleAggregate;
    private readonly int[]? _utf8FieldBuckets;
    private readonly int _utf8FieldBucketMask;

    public CollectionDefinition Schema { get; }
    internal byte[] NameUtf8 { get; }
    public string QuotedTable { get; }
    public string QuotedFtsTable { get; }
    public Dictionary<string, FieldDefinition> FieldMap { get; }
    public Dictionary<string, int> FieldIndexMap { get; }
    internal byte[][] FieldNamesUtf8 { get; }
    public string[] QuotedFieldColumns { get; }
    public JsonEncodedText[] EncodedFieldNames { get; }
    public CompiledFieldReadSpec[] FieldReadSpecs { get; }
    public object?[] DefaultValues { get; }
    public bool[] HasDefault { get; }
    public JsonElement[] DefaultElements { get; }
    public bool HasSearchableFields { get; }
    public bool HasRealFields { get; }
    public bool HasUniqueGroups { get; }
    public bool HasRefFields { get; }
    public string ReturningColumns { get; }
    public string UpdateReturningPositionalSql { get; }
    public string SelectColumnsT0 { get; }
    public int SelectColumnCount { get; }
    public string SelectByIdPositionalSql { get; }
    public string InsertPositionalSql { get; }
    public string DeleteByIdPositionalSql { get; }
    public string DeleteReturningRowidPositionalSql { get; }
    public string LookupRowidSql { get; }
    public string SelectCreatedAtPositionalSql { get; }
    public string SelectVersionAndRowidPositionalSql { get; }
    public string FtsDeleteRowidSql { get; }
    public string FtsDeletePositionalSql { get; }
    public string FtsUpsertSql { get; }
    public string FtsUpsertPositionalSql { get; }
    public string FtsRefreshPositionalSql { get; }
    public string SearchNoWherePositionalSql { get; }
    public string SearchNoWhereZeroOffsetPositionalSql { get; }
    public string SearchCountNoWherePositionalSql { get; }
    public string CountAllSql { get; }
    public string? ExportSelectSqlExpr { get; }
    public bool ExportHasExtraColumn { get; }
    public IReadOnlyList<DeleteChildEdge> DeleteChildren { get; }
    public bool HasDeleteChildren => DeleteChildren.Count > 0;
    public bool HasCascadeChildren { get; }

    public CompiledCollection(CollectionDefinition schema, IReadOnlyList<DeleteChildEdge> deleteChildren)
    {
        Schema = schema;
        NameUtf8 = Encoding.UTF8.GetBytes(schema.Name);
        DeleteChildren = deleteChildren;
        HasCascadeChildren = deleteChildren.Any(static edge => edge.Cascade);
        QuotedTable = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        QuotedFtsTable = Identifiers.Quote(Identifiers.FtsTable(schema.Name));

        var fieldCount = schema.Fields.Count;
        FieldMap = new Dictionary<string, FieldDefinition>(fieldCount, StringComparer.Ordinal);
        FieldIndexMap = new Dictionary<string, int>(fieldCount, StringComparer.Ordinal);
        FieldNamesUtf8 = new byte[fieldCount][];
        QuotedFieldColumns = new string[fieldCount];
        EncodedFieldNames = new JsonEncodedText[fieldCount];
        FieldReadSpecs = new CompiledFieldReadSpec[fieldCount];
        DefaultValues = new object?[fieldCount];
        HasDefault = new bool[fieldCount];
        DefaultElements = new JsonElement[fieldCount];

        var hasSearchable = schema.Mode != CollectionMode.Schema && schema.SearchUndeclared != false;
        for (var i = 0; i < fieldCount; i++)
        {
            var field = schema.Fields[i];
            FieldMap[field.Name] = field;
            FieldIndexMap[field.Name] = i;
            FieldNamesUtf8[i] = Encoding.UTF8.GetBytes(field.Name);
            QuotedFieldColumns[i] = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            var encodedName = JsonEncodedText.Encode(field.Name);
            EncodedFieldNames[i] = encodedName;
            FieldReadSpecs[i] = new CompiledFieldReadSpec(field.Type, field.Required, encodedName, BuildKeyPrefixUtf8(encodedName.EncodedUtf8Bytes, i == 0));
            if (field.Searchable) { hasSearchable = true; }
            if (field.DefaultValue is not null)
            {
                if (SchemaCompiler.CoerceDefault(field) is DefaultLiteral literal)
                {
                    HasDefault[i] = true;
                    DefaultValues[i] = literal.Value;
                    DefaultElements[i] = MaterializeDefaultElement(field.Type, literal.Value);
                }
            }
            else { DefaultElements[i] = EngineJson.NullElement; }
        }

        if (fieldCount > LinearUtf8FieldLookupThreshold)
        {
            var size = (int)BitOperations.RoundUpToPowerOf2((uint)fieldCount * 2u);
            var buckets = new int[size];
            var mask = size - 1;
            for (var i = 0; i < fieldCount; i++)
            {
                var slot = (int)(HashUtf8(FieldNamesUtf8[i]) & (uint)mask);
                while (buckets[slot] != 0) { slot = (slot + 1) & mask; }
                buckets[slot] = i + 1;
            }
            _utf8FieldBuckets = buckets;
            _utf8FieldBucketMask = mask;
        }

        HasSearchableFields = hasSearchable;
        HasRealFields = ContainsRealField(schema.Fields);
        HasUniqueGroups = OpLogApplier.HasUniqueGroups(schema);
        HasRefFields = ContainsRefField(schema.Fields);
        SelectColumnsT0 = DocumentCodec.BuildSelectColumns(schema, "t0");
        ReturningColumns = DocumentCodec.BuildReturningColumns(schema);
        SelectColumnCount = DocumentCodec.SelectColumnCount(schema);
        SelectByIdPositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;";
        InsertPositionalSql = BuildInsertPositionalSql(schema, QuotedTable, QuotedFieldColumns);
        UpdateReturningPositionalSql = BuildUpdateReturningPositionalSql(schema, QuotedTable, QuotedFieldColumns, ReturningColumns);
        DeleteByIdPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1;";
        DeleteReturningRowidPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1 RETURNING rowid;";
        LookupRowidSql = $"SELECT rowid FROM {QuotedTable} WHERE id = @id LIMIT 1;";
        SelectCreatedAtPositionalSql = $"SELECT _created_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        SelectVersionAndRowidPositionalSql = $"SELECT _updated_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        FtsDeleteRowidSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = @rowid;";
        FtsDeletePositionalSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = ?1;";
        FtsUpsertSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (@rowid, @id, @content);";
        FtsRefreshPositionalSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) SELECT ?1, ?2, ?3 WHERE NOT EXISTS (SELECT 1 FROM {QuotedFtsTable} WHERE rowid = ?1 AND doc_id = ?2 AND content = ?3);";
        FtsUpsertPositionalSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (?1, ?2, ?3);";
        SearchNoWherePositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedFtsTable} f INNER JOIN {QuotedTable} t0 ON t0.rowid = f.rowid WHERE {QuotedFtsTable} MATCH ?1 ORDER BY f.rank ASC, t0.rowid ASC LIMIT ?2 OFFSET ?3;";
        SearchNoWhereZeroOffsetPositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedFtsTable} f INNER JOIN {QuotedTable} t0 ON t0.rowid = f.rowid WHERE {QuotedFtsTable} MATCH ?1 ORDER BY f.rank ASC, t0.rowid ASC LIMIT ?2;";
        SearchCountNoWherePositionalSql = $"SELECT COUNT(*) FROM {QuotedFtsTable} WHERE {QuotedFtsTable} MATCH ?1;";
        CountAllSql = $"SELECT COUNT(*) FROM {QuotedTable};";
        ExportSelectSqlExpr = BuildExportSelectSqlExpr(schema, QuotedFieldColumns, HasRealFields);
        ExportHasExtraColumn = schema.Mode == CollectionMode.Hybrid;
    }

    internal bool TryGetFieldIndexUtf8(ReadOnlySpan<byte> nameUtf8, out int index)
    {
        var names = FieldNamesUtf8;
        var len = nameUtf8.Length;
        if (len == 0 || names.Length == 0) { index = -1; return false; }
        var buckets = _utf8FieldBuckets;
        if (buckets is null)
        {
            var first = nameUtf8[0];
            for (var i = 0; i < names.Length; i++)
            {
                var c = names[i];
                if (c.Length == len && c[0] == first && nameUtf8.SequenceEqual(c)) { index = i; return true; }
            }
            index = -1; return false;
        }
        var mask = _utf8FieldBucketMask;
        var slot = (int)(HashUtf8(nameUtf8) & (uint)mask);
        while (true)
        {
            var entry = buckets[slot];
            if (entry == 0) { index = -1; return false; }
            var c = names[entry - 1];
            if (c.Length == len && nameUtf8.SequenceEqual(c)) { index = entry - 1; return true; }
            slot = (slot + 1) & mask;
        }
    }

    internal bool TryMatchSimpleAggregate(
        AggregateRequest request, [NotNullWhen(true)] out CompiledSimpleAggregatePlan? plan, out int filterCount,
        out SimpleScalarValue v0, out SimpleScalarValue v1, out SimpleScalarValue v2, out SimpleScalarValue v3)
    {
        plan = null; filterCount = 0; v0 = v1 = v2 = v3 = default;
        if (request.Explain || request.UsesExpressions() || request.Numbers != AggregateNumbers.Json || (request.GroupBy?.Count ?? 0) > MaxSimpleAggregateGroupBy || (request.Metrics?.Count ?? 0) > MaxSimpleAggregateMetrics) { return false; }
        if (!TryMatchSimpleFilter(request.Where, out filterCount, out var f0, out var f1, out var f2, out var f3, out var opFlags, out v0, out v1, out v2, out v3)) { return false; }
        var filterKey = new SimpleAggregateFilterKey(filterCount, f0, f1, f2, f3, opFlags);
        var groupBy = request.GroupBy;
        var metrics = request.Metrics;
        if (Volatile.Read(ref _lastSimpleAggregate) is { } last && last.Matches(groupBy, metrics, filterKey)) { plan = last; return true; }
        var plans = Volatile.Read(ref _simpleAggregatePlans);
        for (var i = 0; i < plans.Length; i++) { if (plans[i].Matches(groupBy, metrics, filterKey)) { Volatile.Write(ref _lastSimpleAggregate, plans[i]); plan = plans[i]; return true; } }
        if (BuildSimpleAggregatePlan(groupBy, metrics, filterKey) is not { } built) { return false; }
        lock (_simpleAggregateLock)
        {
            var current = _simpleAggregatePlans;
            for (var i = 0; i < current.Length; i++) { if (current[i].Matches(groupBy, metrics, filterKey)) { Volatile.Write(ref _lastSimpleAggregate, current[i]); plan = current[i]; return true; } }
            if (current.Length < MaxSimpleAggregatePlans) { var next = new CompiledSimpleAggregatePlan[current.Length + 1]; current.CopyTo(next, 0); next[current.Length] = built; Volatile.Write(ref _simpleAggregatePlans, next); }
            Volatile.Write(ref _lastSimpleAggregate, built);
            plan = built;
            return true;
        }
    }

    private CompiledSimpleAggregatePlan? BuildSimpleAggregatePlan(IReadOnlyList<string>? groupBy, IReadOnlyList<AggregateMetric>? metrics, SimpleAggregateFilterKey filterKey)
    {
        var gCount = groupBy?.Count ?? 0;
        var hasMetrics = metrics is { Count: > 0 };
        var mCount = hasMetrics ? metrics!.Count : 1;
        var totalCols = gCount + mCount;
        var outputNames = new string[totalCols];
        var keyPrefixes = new byte[totalCols][];
        var isBool = new bool[totalCols];
        var cachedGroupBy = gCount > 0 ? new string[gCount] : [];
        var cachedMetrics = new AggregateMetric[mCount];
        var selectSb = new StringBuilder(128).Append("SELECT ");
        StringBuilder? groupSb = gCount > 0 ? new StringBuilder(64) : null;

        for (var i = 0; i < gCount; i++)
        {
            var field = groupBy![i];
            if (string.IsNullOrWhiteSpace(field) || ContainsOutputName(outputNames, i, field)) { return null; }
            if (SchemaCompiler.ResolveFieldExpression(Schema, field, "t0") is not FieldExpression expr) { return null; }
            outputNames[i] = field; cachedGroupBy[i] = field;
            isBool[i] = QueryCompiler.DeclaredType(Schema, field) == FieldType.Bool;
            keyPrefixes[i] = BuildKeyPrefixUtf8(JsonEncodedText.Encode(field).EncodedUtf8Bytes, i == 0);
            if (i > 0) { selectSb.Append(", "); groupSb!.Append(", "); }
            selectSb.Append(expr.Sql); groupSb!.Append(expr.Sql);
        }

        for (var i = 0; i < mCount; i++)
        {
            var colIdx = gCount + i;
            if (colIdx > 0) { selectSb.Append(", "); }
            if (!hasMetrics)
            {
                if (ContainsOutputName(outputNames, colIdx, "count")) { return null; }
                cachedMetrics[0] = DefaultCountMetric; outputNames[colIdx] = "count";
                keyPrefixes[colIdx] = BuildKeyPrefixUtf8("count"u8, colIdx == 0);
                selectSb.Append("COUNT(*)");
                continue;
            }
            var metric = metrics![i];
            if (metric is null || string.IsNullOrWhiteSpace(metric.As) || !Identifiers.IsValidName(metric.As)
                || !Enum.IsDefined(metric.Function) || ContainsOutputName(outputNames, colIdx, metric.As)) { return null; }
            if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
            {
                cachedMetrics[i] = new AggregateMetric(metric.As, AggregateFunction.Count, null);
                selectSb.Append("COUNT(*)");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(metric.Field) || SchemaCompiler.ResolveFieldExpression(Schema, metric.Field, "t0") is not FieldExpression expr) { return null; }
                var fn = metric.Function switch { AggregateFunction.Count => "COUNT", AggregateFunction.Sum => "SUM", AggregateFunction.Avg => "AVG", AggregateFunction.Min => "MIN", _ => "MAX" };
                cachedMetrics[i] = new AggregateMetric(metric.As, metric.Function, metric.Field);
                selectSb.Append(fn).Append('(').Append(expr.Sql).Append(')');
            }
            outputNames[colIdx] = metric.As;
            keyPrefixes[colIdx] = BuildKeyPrefixUtf8(JsonEncodedText.Encode(metric.As).EncodedUtf8Bytes, colIdx == 0);
        }

        selectSb.Append(" FROM ").Append(QuotedTable).Append(" t0");
        AppendSimpleWhere(selectSb, filterKey.Count, filterKey.F0, filterKey.F1, filterKey.F2, filterKey.F3, filterKey.OpFlags);
        if (groupSb is not null) { var groupClause = groupSb.ToString(); selectSb.Append(" GROUP BY ").Append(groupClause).Append(" ORDER BY ").Append(groupClause); }
        selectSb.Append(" LIMIT ").Append(QueryLimits.MaxAggregateRows + 1).Append(';');
        return new CompiledSimpleAggregatePlan(selectSb.ToString(), outputNames, keyPrefixes, isBool, cachedGroupBy, cachedMetrics, filterKey);
    }

    private static bool ContainsOutputName(string[] names, int count, string candidate)
    {
        for (var i = 0; i < count; i++) { if (string.Equals(names[i], candidate, StringComparison.Ordinal)) { return true; } }
        return false;
    }

    private bool TryMatchSimpleFilter(
        FilterNode? where, out int filterCount, out int f0, out int f1, out int f2, out int f3, out uint opFlags,
        out SimpleScalarValue v0, out SimpleScalarValue v1, out SimpleScalarValue v2, out SimpleScalarValue v3)
    {
        filterCount = 0; f0 = f1 = f2 = f3 = 0; opFlags = 0; v0 = v1 = v2 = v3 = default;
        if (where is null) { return true; }
        if (where.Args is not null) { return false; }
        uint op0 = 0, op1 = 0, op2 = 0, op3 = 0;
        if (where.Op == FilterOperator.And)
        {
            if (where.Children is { Count: > 0 } children)
            {
                if (children.Count > 4) { return false; }
                filterCount = children.Count;
                if (!TryMatchSimpleLeaf(children[0], out f0, out op0, out v0)
                    || (filterCount > 1 && !TryMatchSimpleLeaf(children[1], out f1, out op1, out v1))
                    || (filterCount > 2 && !TryMatchSimpleLeaf(children[2], out f2, out op2, out v2))
                    || (filterCount > 3 && !TryMatchSimpleLeaf(children[3], out f3, out op3, out v3))) { return false; }
            }
        }
        else { filterCount = 1; if (!TryMatchSimpleLeaf(where, out f0, out op0, out v0)) { return false; } }
        opFlags = op0 | (op1 << 3) | (op2 << 6) | (op3 << 9);
        return true;
    }

    private void AppendSimpleWhere(StringBuilder sb, int filterCount, int f0, int f1, int f2, int f3, uint opFlags)
    {
        if (filterCount <= 0) { return; }
        sb.Append(" WHERE ");
        AppendSimplePredicate(sb, f0, opFlags & 0x7u, 1);
        if (filterCount > 1) { sb.Append(" AND "); AppendSimplePredicate(sb, f1, (opFlags >> 3) & 0x7u, 2); }
        if (filterCount > 2) { sb.Append(" AND "); AppendSimplePredicate(sb, f2, (opFlags >> 6) & 0x7u, 3); }
        if (filterCount > 3) { sb.Append(" AND "); AppendSimplePredicate(sb, f3, (opFlags >> 9) & 0x7u, 4); }
    }

    public bool TryMatchSimpleQuery(
        QueryRequest request, [NotNullWhen(true)] out CompiledSimpleQueryPlan? plan, out int filterCount,
        out SimpleScalarValue v0, out SimpleScalarValue v1, out SimpleScalarValue v2, out SimpleScalarValue v3)
    {
        plan = null;
        if ((request.IncludeTotal && request.Offset != 0)
            || !TryMatchSimpleFilter(request.Where, out filterCount, out var f0, out var f1, out var f2, out var f3, out var opFlags, out v0, out v1, out v2, out v3))
        {
            filterCount = 0; v0 = v1 = v2 = v3 = default;
            return false;
        }

        int s0 = 0, s1 = 0, sortCount = 0;
        bool sort0Desc = false, sort1Desc = false;
        if (request.Sort is { Count: > 0 } sorts)
        {
            if (sorts.Count > 2) { return false; }
            sortCount = sorts.Count;
            if (!TryMatchSimpleSort(sorts[0], out s0, out sort0Desc)
                || (sortCount > 1 && !TryMatchSimpleSort(sorts[1], out s1, out sort1Desc))) { return false; }
        }

        if (request.IncludeTotal && filterCount > 0 && ShouldUseCatalogCountPath(f0, f1, f2, f3, filterCount, opFlags, sortCount, s0)) { return false; }
        var flags = (uint)filterCount | ((uint)sortCount << 3) | ((request.Offset == 0 ? 1u : 0u) << 5)
            | (opFlags << 6) | ((sort0Desc ? 1u : 0u) << 18) | ((sort1Desc ? 1u : 0u) << 19);
        plan = GetOrCreateSimpleQueryPlan(new SimpleQueryPlanKey(f0, f1, f2, f3, s0, s1, flags, request.IncludeTotal));
        return true;
    }

    private bool ShouldUseCatalogCountPath(int f0, int f1, int f2, int f3, int filterCount, uint opFlags, int sortCount, int s0) =>
        (NativeFunctions.AreRegistered && sortCount > 0 && s0 != -1 && s0 != -2 && (s0 == -3 ? !QueryCompiler.HasDeclaredIndex(Schema, "updatedAt") : !IsFieldIndexed(s0)))
        || !(IsSimpleSeek(f0, opFlags & 0x7u) || (filterCount > 1 && IsSimpleSeek(f1, (opFlags >> 3) & 0x7u)) || (filterCount > 2 && IsSimpleSeek(f2, (opFlags >> 6) & 0x7u)) || (filterCount > 3 && IsSimpleSeek(f3, (opFlags >> 9) & 0x7u)));
    private bool IsSimpleSeek(int f, uint op) => op != 1u && IsFieldIndexed(f);
    private bool IsFieldIndexed(int f) =>
        f == -1 || Schema.Fields[f] is { Unique: true } or { Type: FieldType.Ref } || Schema.Indexes.Any(i => i.Fields is [var first, ..] && string.Equals(first, Schema.Fields[f].Name, StringComparison.Ordinal));

    private CompiledSimpleQueryPlan GetOrCreateSimpleQueryPlan(SimpleQueryPlanKey key)
    {
        if (Volatile.Read(ref _lastSimple) is { } last && last.Key == key) { return last; }
        if (_simpleQueryPlans.TryGetValue(key, out var cached)) { Volatile.Write(ref _lastSimple, cached); return cached; }
        var built = BuildSimpleQueryPlan(key);
        var plan = _simpleQueryPlans.Count < MaxSimpleQueryPlans ? _simpleQueryPlans.GetOrAdd(key, built) : built;
        Volatile.Write(ref _lastSimple, plan);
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
            keyColumnOrdinals = reuse ? (hasId ? [ResolveSortOrdinal(key.Sort0), ResolveSortOrdinal(key.Sort1)] : [ResolveSortOrdinal(key.Sort0), ResolveSortOrdinal(key.Sort1), 0]) : null;
        }

        var sb = new StringBuilder(256).Append("SELECT ").Append(SelectColumnsT0);
        if (keyColumnOrdinals is null) { for (var i = 0; i < keys.Length; i++) { sb.Append(", ").Append(keys[i].Sql); } }
        var sourceStart = sb.Length;
        sb.Append(" FROM ").Append(QuotedTable).Append(" t0");
        AppendSimpleWhere(sb, filterCount, key.Field0, key.Field1, key.Field2, key.Field3, (key.Flags >> 6) & 0xFFFu);
        if (key.IncludeTotal)
        {
            var source = sb.ToString(sourceStart, sb.Length - sourceStart);
            sb.Insert(sourceStart, $", (SELECT COUNT(*){source})");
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
        var encodedFingerprint = JsonEncodedText.Encode(QueryCompiler.SortFingerprint(keys)).EncodedUtf8Bytes;
        var cursorPrefix = new byte[encodedFingerprint.Length + 13];
        "{\"s\":\""u8.CopyTo(cursorPrefix);
        encodedFingerprint.CopyTo(cursorPrefix.AsSpan(6));
        "\",\"v\":["u8.CopyTo(cursorPrefix.AsSpan(6 + encodedFingerprint.Length));
        return new CompiledSimpleQueryPlan(
            key, sb.ToString(), keys, SelectColumnCount, keys.Length, keyColumnOrdinals,
            cursorPrefix, limitParamIndex, offsetParamIndex);
    }

    private static int ResolveSortOrdinal(int fieldIdx) => fieldIdx switch { -1 => 0, -2 => 1, -3 => 2, _ => 3 + fieldIdx };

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
        fieldIdx = 0; opCode = 0; scalar = default;
        return node is { Args: null } && TryEncodeComparisonOp(node.Op, out opCode)
            && TryResolveSimpleFilterField(node.Field, out fieldIdx) && SimpleScalarValue.TryFromJson(node.Value, out scalar);
    }

    private bool TryMatchSimpleSort(SortSpec? sort, out int fieldIdx, out bool descending)
    {
        fieldIdx = 0; descending = false;
        if (sort is null || !Enum.IsDefined(sort.Direction) || !TryResolveSimpleSortField(sort.Field, out fieldIdx)) { return false; }
        descending = sort.Direction == SortDirection.Desc;
        return true;
    }

    private bool TryResolveSimpleFilterField(string? field, out int fieldIdx)
    {
        if (!string.IsNullOrEmpty(field))
        {
            if (string.Equals(field, "id", StringComparison.Ordinal)) { fieldIdx = -1; return true; }
            if (FieldIndexMap.TryGetValue(field, out var idx) && Schema.Fields[idx].Type is not (FieldType.DateTime or FieldType.Json)) { fieldIdx = idx; return true; }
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
        code = op switch { FilterOperator.Eq => 0u, FilterOperator.Neq => 1u, FilterOperator.Gt => 2u, FilterOperator.Gte => 3u, FilterOperator.Lt => 4u, FilterOperator.Lte => 5u, _ => 99u };
        return code <= 5u;
    }

    internal const int MaxSqlJsonObjectFields = 60;

    internal static bool ContainsRealField(IReadOnlyList<FieldDefinition> fields) => ContainsFieldType(fields, FieldType.Real);

    internal static bool ContainsRefField(IReadOnlyList<FieldDefinition> fields) => ContainsFieldType(fields, FieldType.Ref);

    private static bool ContainsFieldType(IReadOnlyList<FieldDefinition> fields, FieldType type)
    {
        for (var i = 0; i < fields.Count; i++) { if (fields[i].Type == type) { return true; } }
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
        if (schema.Fields.Count > MaxSqlJsonObjectFields || hasRealFields) { return null; }
        var sb = new StringBuilder(256);
        AppendExportRowHeader(sb);
        AppendJsonObjectFieldsSql(sb, schema.Fields, quotedFieldColumns);
        sb.Append(')');
        if (schema.Mode == CollectionMode.Hybrid) { AppendExportExtraColumn(sb); }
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

    internal static void AppendExportTimestampSql(StringBuilder sb, string column) =>
        sb.Append("CASE WHEN substr(").Append(column).Append(", -1) <> 'Z' THEN ").Append(column)
          .Append(" WHEN instr(").Append(column).Append(", '.') = 0 THEN substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1) || '+00:00'")
          .Append(" ELSE rtrim(rtrim(substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1), '0'), '.') || '+00:00' END");

    internal static void AppendExportExtraColumn(StringBuilder sb) =>
        sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE t0._extra END");

    internal static void AppendJsonObjectFieldsSql(StringBuilder sb, IReadOnlyList<FieldDefinition> fields, string[]? quotedFieldColumns)
    {
        if (fields.Count == 0) { sb.Append("json('{}')"); return; }
        sb.Append("json_object(");
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0) { sb.Append(", "); }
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

    internal static byte[] BuildKeyPrefixUtf8(ReadOnlySpan<byte> encodedNameUtf8, bool isFirst)
    {
        var keyPrefix = new byte[encodedNameUtf8.Length + (isFirst ? 3 : 4)];
        var p = 0;
        if (!isFirst) { keyPrefix[p++] = (byte)','; }
        keyPrefix[p++] = (byte)'"';
        encodedNameUtf8.CopyTo(keyPrefix.AsSpan(p));
        p += encodedNameUtf8.Length;
        keyPrefix[p++] = (byte)'"';
        keyPrefix[p] = (byte)':';
        return keyPrefix;
    }

    private static uint HashUtf8(ReadOnlySpan<byte> bytes)
    {
        var hash = 2166136261u;
        for (var i = 0; i < bytes.Length; i++) { hash = (hash ^ bytes[i]) * 16777619u; }
        return hash;
    }

    private static JsonElement MaterializeDefaultElement(FieldType type, object? value)
    {
        if (value is null) { return EngineJson.NullElement; }
        if (type == FieldType.Bool) { return value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement; }
        if (type == FieldType.Json && value is string raw)
        {
            return EngineJson.ParseElement(raw) switch { JsonElement elem => EngineJson.CloneNormalized(elem), JsonParseFailed => EngineJson.ToElement(raw) };
        }
        return EngineJson.ToElement(value);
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

    private static string BuildUpdateReturningPositionalSql(
        CollectionDefinition schema, string quotedTable, string[] quotedFieldColumns, string returningColumns)
    {
        var sets = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        var nextParam = 3;
        if (schema.Mode == CollectionMode.Schemaless) { sets.Append(", _data = ?3"); }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++) { sets.Append(", ").Append(quotedFieldColumns[i]).Append(" = ?").Append(nextParam++); }
            if (schema.Mode == CollectionMode.Hybrid) { sets.Append(", _extra = ?").Append(nextParam); }
        }
        return $"UPDATE {quotedTable} SET {sets} WHERE id = ?1 RETURNING {returningColumns}, rowid;";
    }
}

internal sealed class CompiledSchemaCatalog(
    Dictionary<string, CollectionDefinition> schemas,
    Dictionary<string, CompiledCollection> collections,
    Dictionary<string, List<DeleteChildEdge>> deleteChildren)
{
    private CompiledCollection? _lastCollection = collections.Count == 1 ? GetSingle(collections) : null;

    public Dictionary<string, CollectionDefinition> Schemas { get; } = schemas;
    public Dictionary<string, CompiledCollection> Collections { get; } = collections;
    public Dictionary<string, List<DeleteChildEdge>> DeleteChildren { get; } = deleteChildren;

    public bool TryGetCollection(string name, [NotNullWhen(true)] out CompiledCollection? collection)
    {
        if (Volatile.Read(ref _lastCollection) is { } last
            && (ReferenceEquals(name, last.Schema.Name) || string.Equals(name, last.Schema.Name, StringComparison.Ordinal)))
        {
            collection = last; return true;
        }
        if (Collections.TryGetValue(name, out collection)) { Volatile.Write(ref _lastCollection, collection); return true; }
        return false;
    }

    private static CompiledCollection? GetSingle(Dictionary<string, CompiledCollection> collections)
    {
        foreach (var value in collections.Values) { return value; }
        return null;
    }

    public CompiledSchemaCatalog With(CollectionDefinition changed) =>
        Build(new Dictionary<string, CollectionDefinition>(Schemas, StringComparer.Ordinal) { [changed.Name] = changed });

    public static CompiledSchemaCatalog Build(Dictionary<string, CollectionDefinition> schemas)
    {
        var children = DeleteChildEdge.Build(schemas);
        var compiled = new Dictionary<string, CompiledCollection>(schemas.Count, StringComparer.Ordinal);
        foreach (var kvp in schemas)
        {
            IReadOnlyList<DeleteChildEdge> edges = children.TryGetValue(kvp.Key, out var list) ? list : [];
            compiled[kvp.Key] = SharedDefinitions.Compile(kvp.Value, edges);
        }
        return new CompiledSchemaCatalog(schemas, compiled, children);
    }
}
