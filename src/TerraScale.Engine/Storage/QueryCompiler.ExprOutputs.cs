using System.Diagnostics;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly union SortKeyOutcome(SortKey, QueryCompileError);

internal enum ComputedKind
{
    Plain,
    Bool,
    Untyped,
}

internal sealed record CompiledComputed(
    IReadOnlyList<string> Names,
    IReadOnlyList<ComputedKind> Kinds,
    string ColumnsSql,
    IReadOnlyList<(string Name, object? Value)> Parameters,
    bool UsesClock);

internal readonly union CompileComputedOutcome(CompiledComputed, QueryCompileError);

internal static partial class QueryCompiler
{
    public static SortKeyOutcome CompileSortExpression(
        CollectionDefinition schema,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        ExprNode expr,
        SortSpec sort,
        string alias,
        int index,
        CompiledCollection? compiledCollection = null)
    {
        var parameters = new List<(string Name, object? Value)>();
        var scope = new ExprScope(schema, allCollections, alias, parameters, new Counter($"@_s{index}_") { Compiled = compiledCollection });
        var compiled = CompileExpr(expr, $"sort[{index}].expr", scope, 0);
        if (compiled is not CompiledExpr value)
        {
            return ErrorOf(compiled);
        }
        if (value.Type == ExprType.Any && value.JsonType is not null)
        {
            value = value with { Sql = $"CASE WHEN {value.JsonType} IN ('array', 'object') THEN NULL ELSE {value.Sql} END" };
        }
        return new SortKey(sort.Field, value.Sql, sort.Direction == SortDirection.Desc, parameters);
    }

    public static CompileComputedOutcome CompileComputed(
        CollectionDefinition schema,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        IReadOnlyList<ComputedField> computed,
        string alias,
        CompiledCollection? compiledCollection = null)
    {
        if (computed.Count > QueryLimits.MaxComputedFields)
        {
            return new QueryCompileError($"Select accepts at most {QueryLimits.MaxComputedFields} computed entries.");
        }

        var parameters = new List<(string Name, object? Value)>();
        var counter = new Counter("@_x") { Compiled = compiledCollection };
        var scope = new ExprScope(schema, allCollections, alias, parameters, counter);
        var names = new string[computed.Count];
        var kinds = new ComputedKind[computed.Count];
        var columns = new List<string>(computed.Count * 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < computed.Count; i++)
        {
            var field = computed[i];
            if (!seen.Add(field.As))
            {
                return new QueryCompileError($"Select has two computed entries named '{field.As}'.");
            }
            if (field.As is "id" or "createdAt" or "updatedAt" || IsDeclaredName(schema, field.As))
            {
                return new QueryCompileError($"Computed entry '{field.As}' has the name of a field or relation of '{schema.Name}'; choose another name.");
            }

            var outcome = CompileExpr(field.Expr, $"select[{field.As}].expr", scope, 0);
            if (outcome is not CompiledExpr value)
            {
                return ErrorOf(outcome);
            }

            names[i] = field.As;
            switch (value.Type)
            {
                case ExprType.Bool:
                    kinds[i] = ComputedKind.Bool;
                    columns.Add(value.Sql);
                    columns.Add("NULL");
                    break;
                case ExprType.Any:
                    kinds[i] = ComputedKind.Untyped;
                    columns.Add(value.Sql);
                    columns.Add(TypeSql(value));
                    break;
                case ExprType.Null:
                case ExprType.Text:
                case ExprType.Whole:
                case ExprType.Real:
                case ExprType.Number:
                case ExprType.DateTime:
                    kinds[i] = ComputedKind.Plain;
                    columns.Add(value.Sql);
                    columns.Add("NULL");
                    break;
                default:
                    throw new UnreachableException();
            }
        }

        if (parameters.Count > QueryLimits.MaxParameters)
        {
            return new QueryCompileError($"Select compiles to {parameters.Count} parameters; the maximum is {QueryLimits.MaxParameters}.");
        }
        return new CompiledComputed(names, kinds, string.Join(", ", columns), parameters, counter.UsesClock);
    }

    private static bool IsDeclaredName(CollectionDefinition schema, string name)
    {
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (string.Equals(schema.Fields[i].Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }
        for (var i = 0; i < schema.Relations.Count; i++)
        {
            if (string.Equals(schema.Relations[i].Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static readonly JsonElement JsonNullValue = EngineJson.ParseStandalone("null"u8);
    private static readonly JsonElement JsonTrueValue = EngineJson.ParseStandalone("true"u8);
    private static readonly JsonElement JsonFalseValue = EngineJson.ParseStandalone("false"u8);

    public static JsonElement ComputedValue(ComputedKind kind, object? value, string? jsonType)
    {
        if (value is null)
        {
            return JsonNullValue;
        }
        if (kind == ComputedKind.Bool)
        {
            return value is long b && b != 0 ? JsonTrueValue : JsonFalseValue;
        }
        if (kind == ComputedKind.Untyped)
        {
            if (jsonType is "array" or "object" && value is string raw)
            {
                return EngineJson.ParseStandalone(System.Text.Encoding.UTF8.GetBytes(raw));
            }
            if (jsonType is "true" or "false")
            {
                return jsonType == "true" ? JsonTrueValue : JsonFalseValue;
            }
        }
        return value switch
        {
            long l => JsonSerializer.SerializeToElement(l, EngineJson.Options),
            double d when double.IsFinite(d) => JsonSerializer.SerializeToElement(d, EngineJson.Options),
            string s => JsonSerializer.SerializeToElement(s, EngineJson.Options),
            _ => JsonNullValue,
        };
    }
}

internal readonly record struct CompiledValueExpr(string Sql, FieldType? Type, IReadOnlyList<(string Name, object? Value)> Parameters);

internal readonly union CompileValueOutcome(CompiledValueExpr, QueryCompileError);

internal static partial class QueryCompiler
{
    public static CompileValueOutcome CompileValue(
        CollectionDefinition schema,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        ExprNode expr,
        string alias,
        string parameterPrefix,
        string path,
        CompiledCollection? compiledCollection = null)
    {
        var parameters = new List<(string Name, object? Value)>();
        var scope = new ExprScope(schema, allCollections, alias, parameters, new Counter(parameterPrefix) { Compiled = compiledCollection });
        var compiled = CompileExpr(expr, path, scope, 0);
        if (compiled is not CompiledExpr value)
        {
            return ErrorOf(compiled);
        }
        FieldType? type = value.Type switch
        {
            ExprType.Text => FieldType.Text,
            ExprType.Whole => FieldType.Whole,
            ExprType.Real or ExprType.Number => FieldType.Real,
            ExprType.Bool => FieldType.Bool,
            ExprType.DateTime => FieldType.DateTime,
            ExprType.Null or ExprType.Any => null,
            _ => throw new UnreachableException(),
        };
        return new CompiledValueExpr(value.Sql, type, parameters);
    }
}
