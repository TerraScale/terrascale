using System.Globalization;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct QueryCompileError(string Message);

public static class QueryLimits
{
    public const int MaxInValues = 500;
    public const int MaxParameters = 1000;
    public const int MaxFilterNodes = 256;
    public const int MaxFilterDepth = 16;
    public const int MaxSortEntries = 16;
    public const int MaxIncludes = 16;
    public const int MaxRelationDepth = 4;
    public const int MaxIncludeLimit = 1000;
    public const long MaxIncludedBytes = 64L * 1024 * 1024;
    public const int IncludedDocumentChargeBytes = 128;
    public const int IncludedFieldChargeBytes = 8;
    public const int MaxGroupBy = 16;
    public const int MaxMetrics = 16;
    public const int MaxAggregateRows = 10_000;
    public const int MaxSearchQueryLength = 512;
    public const int MaxSearchTokens = 32;
    public const int MaxCursorLength = 4096;
    public const int MaxComputedFields = 32;
}

public readonly record struct CompiledWhere(
    string Sql,
    IReadOnlyList<(string Name, object? Value)> Parameters);

public readonly union CompileWhereOutcome(CompiledWhere, QueryCompileError);

public readonly record struct ResolvedRelation(
    string Name,
    string TargetCollection,
    string LocalField,
    string TargetField,
    bool Many);

public readonly union ResolveRelationOutcome(ResolvedRelation, QueryCompileError);

public readonly record struct CompiledOrderBy(string Sql);

public readonly union BuildOrderByOutcome(CompiledOrderBy, QueryCompileError);

internal static partial class QueryCompiler
{
    public static ResolveRelationOutcome ResolveRelation(
        CollectionDefinition source,
        string relationName,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections)
    {
        for (var i = 0; i < source.Relations.Count; i++)
        {
            var rel = source.Relations[i];
            if (rel.Name == relationName)
            {
                if (!allCollections.ContainsKey(rel.TargetCollection))
                {
                    return new QueryCompileError($"Relation '{relationName}' target collection '{rel.TargetCollection}' does not exist.");
                }
                return new ResolvedRelation(rel.Name, rel.TargetCollection, rel.LocalField, rel.TargetField, rel.Many);
            }
        }

        for (var i = 0; i < source.Fields.Count; i++)
        {
            var field = source.Fields[i];
            if (field.Type == FieldType.Ref && field.RefCollection is { } target)
            {
                var inferredName = field.Name.EndsWith("Id", StringComparison.Ordinal) && field.Name.Length > 2
                    ? field.Name[..^2]
                    : field.Name.EndsWith("_id", StringComparison.Ordinal) && field.Name.Length > 3
                        ? field.Name[..^3]
                        : field.Name;
                if (field.Name == relationName || inferredName == relationName)
                {
                    if (!allCollections.ContainsKey(target))
                    {
                        return new QueryCompileError($"Ref target collection '{target}' does not exist.");
                    }
                    return new ResolvedRelation(relationName, target, field.Name, "id", Many: false);
                }
            }
        }

        foreach (var candidate in allCollections.Values)
        {
            if (candidate.Name == relationName)
            {
                for (var i = 0; i < candidate.Fields.Count; i++)
                {
                    var field = candidate.Fields[i];
                    if (field.Type == FieldType.Ref && field.RefCollection == source.Name)
                    {
                        return new ResolvedRelation(relationName, candidate.Name, "id", field.Name, Many: true);
                    }
                }
            }
        }

        return new QueryCompileError($"Relation '{relationName}' is not defined on collection '{source.Name}'.");
    }

    public static CompileWhereOutcome CompileWhere(
        CollectionDefinition schema,
        FilterNode? filter,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias = "t0",
        bool rowsKnown = false,
        string parameterPrefix = "@p",
        RelatedProbe? probe = null,
        CompiledCollection? compiled = null)
    {
        if (filter is null)
        {
            return new CompiledWhere("1 = 1", []);
        }

        var oneRow = NamesOneRow(schema, filter);
        var counter = new Counter(parameterPrefix) { RowsKnown = rowsKnown, OneRow = oneRow, Compiled = compiled };
        var result = CompileWhole(schema, filter, allCollections, alias, counter);
        return result is CompiledWhere plain && probe is not null && counter.HasRelation && !oneRow && !probe.ReadsOwnIndex(plain.Sql)
            ? CompileWhole(schema, filter, allCollections, alias, new Counter(parameterPrefix) { RowsKnown = rowsKnown, Probe = probe, Compiled = compiled })
            : result;
    }

    private static CompileWhereOutcome CompileWhole(
        CollectionDefinition schema, FilterNode filter, IReadOnlyDictionary<string, CollectionDefinition> allCollections, string alias, Counter counter)
    {
        var parameters = new List<(string Name, object? Value)>();
        return CompileNode(schema, filter, allCollections, alias, parameters, counter, depth: 0) switch
        {
            CompiledSql when parameters.Count > QueryLimits.MaxParameters =>
                new QueryCompileError($"Filter compiles to {parameters.Count} parameters; the maximum is {QueryLimits.MaxParameters}."),
            CompiledSql sql => new CompiledWhere(sql.Sql, parameters),
            QueryCompileError err => err,
        };
    }

    public static FieldType? DeclaredType(CollectionDefinition schema, string fieldPath)
    {
        if (fieldPath is "createdAt" or "updatedAt")
        {
            return FieldType.DateTime;
        }
        if (fieldPath == "id")
        {
            return FieldType.Text;
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return null;
        }
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (string.Equals(schema.Fields[i].Name, fieldPath, StringComparison.Ordinal))
            {
                return schema.Fields[i].Type;
            }
        }
        return null;
    }

    private readonly record struct CompiledSql(string Sql);

    private readonly union CompileFragmentOutcome(CompiledSql, QueryCompileError);

    private static CompileFragmentOutcome CompileNode(
        CollectionDefinition schema,
        FilterNode? node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        if (node is null)
        {
            return new QueryCompileError("Filter nodes cannot be null.");
        }
        if (++counter.Nodes > QueryLimits.MaxFilterNodes)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxFilterNodes} nodes.");
        }
        if (depth > QueryLimits.MaxFilterDepth)
        {
            return new QueryCompileError($"Filter nesting depth exceeds limit of {QueryLimits.MaxFilterDepth}.");
        }
        if (!Enum.IsDefined(node.Op))
        {
            return new QueryCompileError("Filter operator is not supported.");
        }

        if (node.Args is not null)
        {
            return CompileArgsNode(schema, node, allCollections, alias, parameters, counter, depth);
        }

        if (node.Op is FilterOperator.Between or FilterOperator.IsEmpty)
        {
            return CompileShortFormExpression(schema, node, allCollections, alias, parameters, counter, depth);
        }

        if (node.Op is FilterOperator.And or FilterOperator.Or)
        {
            return CompileJunction(schema, node, allCollections, alias, parameters, counter, depth);
        }

        if (node.Op == FilterOperator.Not)
        {
            if (node.Children is not { Count: 1 } children)
            {
                return new QueryCompileError("Not operator requires exactly one child filter.");
            }
            var inner = CompileNode(schema, children[0], allCollections, alias, parameters, counter, depth + 1);
            return inner switch
            {
                CompiledSql sql => new CompiledSql($"COALESCE(NOT ({sql.Sql}), 1)"),
                QueryCompileError err => err,
            };
        }

        if (node.Op == FilterOperator.Relation)
        {
            if (string.IsNullOrWhiteSpace(node.RelationName))
            {
                return new QueryCompileError("Relation filter requires relationName.");
            }
            var relOutcome = ResolveRelation(schema, node.RelationName, allCollections);
            return relOutcome switch
            {
                QueryCompileError relErr => relErr,
                ResolvedRelation rel => CompileRelationExists(schema, rel, node.RelationFilter, allCollections, alias, parameters, counter, depth),
            };
        }

        if (node.Fields is { } tupleFields)
        {
            return CompileTupleMembership(schema, node, tupleFields, alias, parameters, counter);
        }

        if (string.IsNullOrWhiteSpace(node.Field))
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a field.");
        }

        var fieldPath = node.Field;
        var resolved = SchemaCompiler.ResolveFieldExpression(schema, fieldPath, alias);
        return resolved switch
        {
            FieldExpression field => CompileLeaf(schema, node, WrapJsonExtract(field.Sql, counter.Compiled), fieldPath, DeclaredType(schema, fieldPath), parameters, counter),
            FieldPathError err => new QueryCompileError($"Filter {err.Message}"),
        };
    }

    private static CompileFragmentOutcome CompileJunction(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        if (node.Children is null || node.Children.Count == 0)
        {
            return new CompiledSql(node.Op == FilterOperator.And ? "1 = 1" : "1 = 0");
        }
        var joiner = node.Op == FilterOperator.And ? " AND " : " OR ";
        if (node.Children.Count == 1)
        {
            return CompileNode(schema, node.Children[0], allCollections, alias, parameters, counter, depth + 1) switch
            {
                CompiledSql sql => new CompiledSql($"({sql.Sql})"),
                QueryCompileError err => err,
            };
        }
        if (node.Children.Count == 2)
        {
            return CompileNode(schema, node.Children[0], allCollections, alias, parameters, counter, depth + 1) switch
            {
                QueryCompileError err => err,
                CompiledSql first => CompileNode(schema, node.Children[1], allCollections, alias, parameters, counter, depth + 1) switch
                {
                    QueryCompileError err => err,
                    CompiledSql second => new CompiledSql(string.Concat("(", first.Sql, ")", joiner, "(", second.Sql, ")")),
                },
            };
        }
        var parts = new List<string>(node.Children.Count);
        for (var i = 0; i < node.Children.Count; i++)
        {
            var childOutcome = CompileNode(schema, node.Children[i], allCollections, alias, parameters, counter, depth + 1);
            var error = childOutcome switch
            {
                CompiledSql sql => AddFragment(parts, sql.Sql),
                QueryCompileError err => (QueryCompileError?)err,
            };
            if (error is { } failed)
            {
                return failed;
            }
        }
        return new CompiledSql(string.Join(joiner, parts));
    }

    private static QueryCompileError? AddFragment(List<string> parts, string sql)
    {
        parts.Add($"({sql})");
        return null;
    }

    private sealed class Counter(string prefix = "@p")
    {
        private static readonly string[] ParamNames = ["@p1", "@p2", "@p3", "@p4", "@p5", "@p6", "@p7", "@p8", "@p9", "@p10", "@p11", "@p12", "@p13", "@p14", "@p15", "@p16", "@p17", "@p18", "@p19", "@p20", "@p21", "@p22", "@p23", "@p24", "@p25", "@p26", "@p27", "@p28", "@p29", "@p30", "@p31", "@p32"];

        private int _param;
        private int _alias;

        public int Nodes { get; set; }

        public int RelationDepth { get; set; }

        public bool RowsKnown { get; init; }

        public bool OneRow { get; init; }

        public RelatedProbe? Probe { get; set; }

        public CompiledCollection? Compiled { get; set; }

        public bool HasRelation { get; set; }

        public bool UsesClock { get; set; }

        public bool UsesZone { get; set; }

        public string NextParam()
        {
            var next = ++_param;
            var idx = next - 1;
            return prefix == "@p" && idx < ParamNames.Length ? ParamNames[idx] : $"{prefix}{next}";
        }

        public int NextAlias() => ++_alias;
    }

    internal static string NextUpdatedAtSql(string now) =>
        $"CASE WHEN _updated_at < {now} THEN {now} ELSE strftime('%Y-%m-%dT%H:%M:%f0000Z', substr(_updated_at, 1, 23), '+0.001 seconds') END";

    public static string FormatTimestamp(DateTimeOffset value) =>
        string.Create(28, value.UtcDateTime, static (span, dt) =>
        {
            Write4(span, 0, dt.Year);
            span[4] = '-';
            Write2(span, 5, dt.Month);
            span[7] = '-';
            Write2(span, 8, dt.Day);
            span[10] = 'T';
            Write2(span, 11, dt.Hour);
            span[13] = ':';
            Write2(span, 14, dt.Minute);
            span[16] = ':';
            Write2(span, 17, dt.Second);
            span[19] = '.';
            var frac = (int)(dt.Ticks % TimeSpan.TicksPerSecond);
            Write7(span, 20, frac);
            span[27] = 'Z';
        });

    public static DateTimeOffset ParseTimestamp(string value)
    {
        if (value.Length == 28
            && value[4] == '-'
            && value[7] == '-'
            && value[10] == 'T'
            && value[13] == ':'
            && value[16] == ':'
            && value[19] == '.'
            && value[27] == 'Z'
            && TryParse4(value, 0, out var year)
            && TryParse2(value, 5, out var month)
            && TryParse2(value, 8, out var day)
            && TryParse2(value, 11, out var hour)
            && TryParse2(value, 14, out var minute)
            && TryParse2(value, 17, out var second)
            && TryParse7(value, 20, out var frac)
            && year is >= 1 and <= 9999
            && month is >= 1 and <= 12
            && day >= 1
            && day <= DateTime.DaysInMonth(year, month)
            && hour is >= 0 and <= 23
            && minute is >= 0 and <= 59
            && second is >= 0 and <= 59)
        {
            var dt = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(frac);
            return new DateTimeOffset(dt, TimeSpan.Zero);
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UnixEpoch;
    }

    private struct CachedUtcDay
    {
        public int Year;
        public int Month;
        public int Day;
        public long DayTicks;
    }

    [ThreadStatic]
    private static CachedUtcDay _cachedDay;

    public static DateTimeOffset ParseTimestampUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 28
            && utf8[4] == (byte)'-'
            && utf8[7] == (byte)'-'
            && utf8[10] == (byte)'T'
            && utf8[13] == (byte)':'
            && utf8[16] == (byte)':'
            && utf8[19] == (byte)'.'
            && utf8[27] == (byte)'Z'
            && TryParse4Utf8(utf8, 0, out var year)
            && TryParse2Utf8(utf8, 5, out var month)
            && TryParse2Utf8(utf8, 8, out var day)
            && TryParse2Utf8(utf8, 11, out var hour)
            && TryParse2Utf8(utf8, 14, out var minute)
            && TryParse2Utf8(utf8, 17, out var second)
            && TryParse7Utf8(utf8, 20, out var frac)
            && hour <= 23
            && minute <= 59
            && second <= 59)
        {
            long dayTicks;
            var cached = _cachedDay;
            if (year != 0 && cached.Year == year && cached.Month == month && cached.Day == day)
            {
                dayTicks = cached.DayTicks;
            }
            else if (year is >= 1 and <= 9999
                && month is >= 1 and <= 12
                && day >= 1
                && day <= DateTime.DaysInMonth(year, month))
            {
                dayTicks = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc).Ticks;
                _cachedDay = new CachedUtcDay { Year = year, Month = month, Day = day, DayTicks = dayTicks };
            }
            else
            {
                return ParseTimestamp(System.Text.Encoding.UTF8.GetString(utf8));
            }

            var ticks = dayTicks + ((hour * 3600L) + (minute * 60L) + second) * TimeSpan.TicksPerSecond + frac;
            return new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc), TimeSpan.Zero);
        }

        return ParseTimestamp(System.Text.Encoding.UTF8.GetString(utf8));
    }

    private static bool TryParse2Utf8(ReadOnlySpan<byte> s, int pos, out int value)
    {
        var d0 = (uint)(s[pos] - (byte)'0');
        var d1 = (uint)(s[pos + 1] - (byte)'0');
        if (d0 <= 9 && d1 <= 9)
        {
            value = (int)((d0 * 10) + d1);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse4Utf8(ReadOnlySpan<byte> s, int pos, out int value)
    {
        var d0 = (uint)(s[pos] - (byte)'0');
        var d1 = (uint)(s[pos + 1] - (byte)'0');
        var d2 = (uint)(s[pos + 2] - (byte)'0');
        var d3 = (uint)(s[pos + 3] - (byte)'0');
        if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9)
        {
            value = (int)((d0 * 1000) + (d1 * 100) + (d2 * 10) + d3);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse7Utf8(ReadOnlySpan<byte> s, int pos, out int value)
    {
        var acc = 0;
        for (var i = 0; i < 7; i++)
        {
            var d = (uint)(s[pos + i] - (byte)'0');
            if (d > 9)
            {
                value = 0;
                return false;
            }
            acc = (acc * 10) + (int)d;
        }
        value = acc;
        return true;
    }

    private static void Write2(Span<char> dst, int pos, int value)
    {
        dst[pos] = (char)('0' + (value / 10));
        dst[pos + 1] = (char)('0' + (value % 10));
    }

    private static void Write4(Span<char> dst, int pos, int value)
    {
        dst[pos] = (char)('0' + (value / 1000));
        dst[pos + 1] = (char)('0' + ((value / 100) % 10));
        dst[pos + 2] = (char)('0' + ((value / 10) % 10));
        dst[pos + 3] = (char)('0' + (value % 10));
    }

    private static void Write7(Span<char> dst, int pos, int value)
    {
        dst[pos + 6] = (char)('0' + (value % 10));
        value /= 10;
        dst[pos + 5] = (char)('0' + (value % 10));
        value /= 10;
        dst[pos + 4] = (char)('0' + (value % 10));
        value /= 10;
        dst[pos + 3] = (char)('0' + (value % 10));
        value /= 10;
        dst[pos + 2] = (char)('0' + (value % 10));
        value /= 10;
        dst[pos + 1] = (char)('0' + (value % 10));
        dst[pos] = (char)('0' + (value / 10));
    }

    private static bool TryParse2(string s, int pos, out int value)
    {
        var d0 = (uint)(s[pos] - '0');
        var d1 = (uint)(s[pos + 1] - '0');
        if (d0 <= 9 && d1 <= 9)
        {
            value = (int)((d0 * 10) + d1);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse4(string s, int pos, out int value)
    {
        var d0 = (uint)(s[pos] - '0');
        var d1 = (uint)(s[pos + 1] - '0');
        var d2 = (uint)(s[pos + 2] - '0');
        var d3 = (uint)(s[pos + 3] - '0');
        if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9)
        {
            value = (int)((d0 * 1000) + (d1 * 100) + (d2 * 10) + d3);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse7(string s, int pos, out int value)
    {
        var acc = 0;
        for (var i = 0; i < 7; i++)
        {
            var d = (uint)(s[pos + i] - '0');
            if (d > 9)
            {
                value = 0;
                return false;
            }
            acc = (acc * 10) + (int)d;
        }
        value = acc;
        return true;
    }

    public static bool TryNormalizeTimestamp(string? raw, out string normalized)
    {
        if (raw is { Length: > 0 } && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            normalized = FormatTimestamp(parsed);
            return true;
        }
        normalized = string.Empty;
        return false;
    }

    public static bool IsFiniteOrNonNumeric(JsonElement element) =>
        element.ValueKind != JsonValueKind.Number
        || element.TryGetInt64(out _)
        || element.TryGetDouble(out var real) && double.IsFinite(real);

    internal static string WrapJsonExtract(string expr, CompiledCollection? compiled)
    {
        if (!expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
        {
            return expr;
        }

        var comma = expr.IndexOf(',', JsonExtractPrefix.Length);
        if (comma <= JsonExtractPrefix.Length)
        {
            return expr;
        }

        var rawTarget = expr.AsSpan(JsonExtractPrefix.Length, comma - JsonExtractPrefix.Length).Trim();
        var alreadyWrapped = rawTarget.StartsWith("ts_json(") && rawTarget.Length > 8 && rawTarget[^1] == ')';
        var innerTarget = alreadyWrapped ? rawTarget["ts_json(".Length..^1].Trim() : rawTarget;
        var sqlCol = ExtractSqlColumnName(innerTarget);
        var keepLegacy = compiled is not null && sqlCol.Length > 0 && compiled.HasLegacyExpressionIndexOnColumn(sqlCol);

        if (keepLegacy)
        {
            return alreadyWrapped
                ? $"json_extract({innerTarget}{expr.AsSpan(comma)}"
                : expr;
        }

        return alreadyWrapped
            ? expr
            : $"json_extract(ts_json({innerTarget}){expr.AsSpan(comma)}";
    }

    internal static string WrapJsonColumn(string colExpr, CompiledCollection? compiled)
    {
        var trimmed = colExpr.AsSpan().Trim();
        var alreadyWrapped = trimmed.StartsWith("ts_json(") && trimmed.Length > 8 && trimmed[^1] == ')';
        var innerTarget = alreadyWrapped ? trimmed["ts_json(".Length..^1].Trim() : trimmed;
        var sqlCol = ExtractSqlColumnName(innerTarget);
        var keepLegacy = compiled is not null && sqlCol.Length > 0 && compiled.HasLegacyExpressionIndexOnColumn(sqlCol);

        if (keepLegacy)
        {
            return alreadyWrapped ? innerTarget.ToString() : colExpr;
        }

        return alreadyWrapped ? colExpr : $"ts_json({colExpr})";
    }

    private static string ExtractSqlColumnName(ReadOnlySpan<char> target)
    {
        var dot = target.LastIndexOf('.');
        var col = dot >= 0 ? target[(dot + 1)..] : target;
        if (col.Length >= 2 && col[0] == '"' && col[^1] == '"')
        {
            col = col[1..^1];
        }

        return col.ToString();
    }
}
