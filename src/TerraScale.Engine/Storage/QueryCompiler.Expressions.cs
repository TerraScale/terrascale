using System.Diagnostics;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private const string OverflowSql = "abs(-9223372036854775807 - 1)";

    internal enum ExprType
    {
        Null,
        Any,
        Text,
        Whole,
        Real,
        Number,
        Bool,
        DateTime,
    }

    private readonly record struct CompiledExpr(
        string Sql,
        ExprType Type,
        string? JsonType = null,
        bool Unsealed = false,
        int LiteralParam = -1,
        JsonElement? Literal = null);

    private readonly union ExprOutcome(CompiledExpr, QueryCompileError);

    private sealed record ExprScope(
        CollectionDefinition Schema,
        IReadOnlyDictionary<string, CollectionDefinition> AllCollections,
        string Alias,
        List<(string Name, object? Value)> Parameters,
        Counter Counter);

    private static QueryCompileError ErrorOf(ExprOutcome outcome) => outcome switch
    {
        QueryCompileError err => err,
        CompiledExpr => new QueryCompileError("Expression could not be compiled."),
    };

    private static QueryCompileError ExprError(string path, string message) =>
        new($"Expression at {path}: {message}");

    private static string TypeName(ExprType type) => type switch
    {
        ExprType.Null => "null",
        ExprType.Any => "untyped",
        ExprType.Text => "Text",
        ExprType.Whole => "Whole",
        ExprType.Real => "Real",
        ExprType.Number => "a number",
        ExprType.Bool => "Bool",
        ExprType.DateTime => "DateTime",
        _ => throw new UnreachableException(),
    };

    private static bool IsNumeric(ExprType type) => type is ExprType.Whole or ExprType.Real or ExprType.Number;

    private static ExprOutcome CompileExpr(ExprNode node, string path, ExprScope scope, int depth)
    {
        var raw = CompileExprRaw(node, path, scope, depth);
        return raw switch
        {
            CompiledExpr expr => Seal(expr),
            QueryCompileError err => err,
        };
    }

    private static CompiledExpr Seal(CompiledExpr expr) => expr.Unsealed
        ? expr with
        {
            Sql = $"(SELECT CASE WHEN typeof(_xv) IN ('integer', 'null') THEN _xv ELSE {OverflowSql} END FROM (SELECT {expr.Sql} AS _xv))",
            Unsealed = false,
        }
        : expr;

    private static ExprOutcome CompileExprRaw(ExprNode node, string path, ExprScope scope, int depth)
    {
        if (++scope.Counter.Nodes > QueryLimits.MaxFilterNodes)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxFilterNodes} nodes.");
        }
        if (depth > QueryLimits.MaxFilterDepth)
        {
            return new QueryCompileError($"Filter nesting depth exceeds limit of {QueryLimits.MaxFilterDepth}.");
        }

        return node.Kind switch
        {
            ExprKind.Field => CompileFieldRef(node.Field ?? string.Empty, path, scope),
            ExprKind.Value => CompileLiteral(node, path, scope),
            ExprKind.Call => CompileCall(node, path, scope, depth),
            ExprKind.Predicate => CompilePredicateExpr(node.Predicate, scope, depth),
            _ => throw new UnreachableException(),
        };
    }

    private static ExprOutcome CompilePredicateExpr(FilterNode? predicate, ExprScope scope, int depth)
    {
        var compiled = CompileNode(scope.Schema, predicate, scope.AllCollections, scope.Alias, scope.Parameters, scope.Counter, depth + 1);
        return compiled switch
        {
            CompiledSql sql => new CompiledExpr($"({sql.Sql})", ExprType.Bool),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileFieldRef(string fieldPath, string path, ExprScope scope)
    {
        var resolved = SchemaCompiler.ResolveFieldExpression(scope.Schema, fieldPath, scope.Alias);
        if (resolved is not FieldExpression field)
        {
            return resolved switch
            {
                FieldPathError err => ExprError(path, err.Message),
                FieldExpression => ExprError(path, $"Field '{fieldPath}' could not be resolved."),
            };
        }

        if (field.Sql.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
        {
            var wrapped = WrapJsonExtract(field.Sql, scope.Counter.Compiled);
            return new CompiledExpr(wrapped, ExprType.Any, $"{JsonTypePrefix}{wrapped[JsonExtractPrefix.Length..]}");
        }

        return DeclaredType(scope.Schema, fieldPath) switch
        {
            FieldType.Text or FieldType.Ref => new CompiledExpr(field.Sql, ExprType.Text),
            FieldType.Whole => new CompiledExpr(field.Sql, ExprType.Whole),
            FieldType.Real => new CompiledExpr(field.Sql, ExprType.Real),
            FieldType.Bool => new CompiledExpr(field.Sql, ExprType.Bool),
            FieldType.DateTime => new CompiledExpr(field.Sql, ExprType.DateTime),
            FieldType.Json => CompileJsonColumnExpr(field.Sql, scope.Counter.Compiled),
            null => new CompiledExpr(field.Sql, ExprType.Any),
            _ => throw new UnreachableException(),
        };
    }

    private static CompiledExpr CompileJsonColumnExpr(string sql, CompiledCollection? compiled)
    {
        var wrappedCol = WrapJsonColumn(sql, compiled);
        return new CompiledExpr($"json_extract({wrappedCol}, '$')", ExprType.Any, $"json_type({wrappedCol})");
    }

    private static string AddParameter(ExprScope scope, object? value, out int index)
    {
        var name = scope.Counter.NextParam();
        index = scope.Parameters.Count;
        scope.Parameters.Add((name, value));
        return name;
    }

    private static ExprOutcome CompileLiteral(ExprNode node, string path, ExprScope scope)
    {
        var value = node.Value ?? default;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new CompiledExpr("NULL", ExprType.Null);
        }
        if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            return ExprError(path, "A list or object value is only allowed as the list of In or NotIn.");
        }

        var type = node.ValueType switch
        {
            "Text" => ExprType.Text,
            "Whole" => ExprType.Whole,
            "Real" => ExprType.Real,
            "Bool" => ExprType.Bool,
            "DateTime" => ExprType.DateTime,
            _ => value.ValueKind switch
            {
                JsonValueKind.String => ExprType.Text,
                JsonValueKind.True or JsonValueKind.False => ExprType.Bool,
                JsonValueKind.Number => value.TryGetInt64(out _) ? ExprType.Whole : ExprType.Real,
                JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null => ExprType.Null,
                _ => throw new UnreachableException(),
            },
        };

        object? bound = null;
        switch (type)
        {
            case ExprType.Text when value.ValueKind == JsonValueKind.String:
                bound = value.GetString();
                break;
            case ExprType.Whole when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var whole):
                bound = whole;
                break;
            case ExprType.Real when value.ValueKind == JsonValueKind.Number:
                bound = value.GetDouble();
                break;
            case ExprType.Bool when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                bound = value.ValueKind == JsonValueKind.True ? 1L : 0L;
                break;
            case ExprType.DateTime when value.ValueKind == JsonValueKind.String && TryNormalizeTimestamp(value.GetString(), out var stamp):
                bound = stamp;
                break;
            case ExprType.Null:
            case ExprType.Any:
            case ExprType.Number:
            case ExprType.Text:
            case ExprType.Whole:
            case ExprType.Real:
            case ExprType.Bool:
            case ExprType.DateTime:
                return ExprError(path, $"Value {value.GetRawText()} is not a valid {node.ValueType ?? TypeName(type)}.");
        }

        var name = AddParameter(scope, bound, out var index);
        return new CompiledExpr(name, type, LiteralParam: index, Literal: value);
    }

    private static ExprOutcome AsNumber(CompiledExpr e, string path, string op) => e.Type switch
    {
        ExprType.Whole or ExprType.Real or ExprType.Number or ExprType.Null => e,
        ExprType.Any => new CompiledExpr($"CASE WHEN {TypeSql(e)} IN ('integer', 'real') THEN {e.Sql} END", ExprType.Number),
        ExprType.Text or ExprType.Bool or ExprType.DateTime => ExprError(path, $"{op} needs a number; this is {TypeName(e.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome AsWhole(CompiledExpr e, string path, string op) => e.Type switch
    {
        ExprType.Whole or ExprType.Null => e,
        ExprType.Any => new CompiledExpr($"CASE WHEN {TypeSql(e)} = 'integer' THEN {e.Sql} END", ExprType.Whole),
        ExprType.Number => new CompiledExpr($"CASE WHEN typeof({e.Sql}) = 'integer' THEN {e.Sql} END", ExprType.Whole),
        ExprType.Real or ExprType.Text or ExprType.Bool or ExprType.DateTime => ExprError(path, $"{op} needs a Whole number; this is {TypeName(e.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome AsText(CompiledExpr e, string path, string op) => e.Type switch
    {
        ExprType.Text or ExprType.Null => e,
        ExprType.Any => new CompiledExpr($"CASE WHEN {TypeSql(e)} = 'text' THEN {e.Sql} END", ExprType.Text),
        ExprType.Whole or ExprType.Real or ExprType.Number or ExprType.Bool or ExprType.DateTime =>
            ExprError(path, $"{op} needs Text; this is {TypeName(e.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome AsBool(CompiledExpr e, string path, string op) => e.Type switch
    {
        ExprType.Bool or ExprType.Null => e,
        ExprType.Any when e.JsonType is { } jt => new CompiledExpr($"CASE {jt} WHEN 'true' THEN 1 WHEN 'false' THEN 0 END", ExprType.Bool),
        ExprType.Any => ExprError(path, $"{op} needs a Bool; this value has no known type."),
        ExprType.Text or ExprType.Whole or ExprType.Real or ExprType.Number or ExprType.DateTime =>
            ExprError(path, $"{op} needs a Bool; this is {TypeName(e.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome AsDateTime(CompiledExpr e, string path, string op, ExprScope scope)
    {
        switch (e.Type)
        {
            case ExprType.DateTime:
            case ExprType.Null:
                return e;
            case ExprType.Any:
                return new CompiledExpr($"CASE WHEN {TypeSql(e)} = 'text' THEN {e.Sql} END", ExprType.DateTime);
            case ExprType.Text when e.LiteralParam >= 0 && e.Literal is { ValueKind: JsonValueKind.String } lit:
                if (!TryNormalizeTimestamp(lit.GetString(), out var stamp))
                {
                    return ExprError(path, $"{op} needs an ISO-8601 date-time; '{lit.GetString()}' is not one.");
                }
                scope.Parameters[e.LiteralParam] = (scope.Parameters[e.LiteralParam].Name, stamp);
                return e with { Type = ExprType.DateTime };
            case ExprType.Text:
            case ExprType.Whole:
            case ExprType.Real:
            case ExprType.Number:
            case ExprType.Bool:
                return ExprError(path, $"{op} needs a DateTime; this is {TypeName(e.Type)}.");
        }
        return ExprError(path, $"{op} needs a DateTime.");
    }

    private static string TypeSql(CompiledExpr e) => e.JsonType ?? $"typeof({e.Sql})";

    private static ExprOutcome CompileCall(ExprNode node, string path, ExprScope scope, int depth)
    {
        var args = node.Args ?? [];
        var op = node.Function.ToString();
        var arity = ExpectedArity(node.Function);
        if (args.Count < arity.Min || args.Count > arity.Max)
        {
            var expected = arity.Min == arity.Max ? $"{arity.Min}" : arity.Max == int.MaxValue ? $"at least {arity.Min}" : $"{arity.Min} to {arity.Max}";
            return ExprError(path, $"{op} takes {expected} argument(s); it has {args.Count}.");
        }

        var arithmetic = node.Function is ExprFunction.Add or ExprFunction.Sub or ExprFunction.Mul or ExprFunction.Neg;
        var compiled = new CompiledExpr[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var childPath = $"{path}.args[{i}]";
            if (IsConstantArg(node.Function, i))
            {
                compiled[i] = new CompiledExpr("NULL", ExprType.Null, Literal: args[i].Kind == ExprKind.Value ? args[i].Value : null);
                continue;
            }
            var outcome = arithmetic
                ? CompileExprRaw(args[i], childPath, scope, depth + 1)
                : CompileExpr(args[i], childPath, scope, depth + 1);
            if (outcome is not CompiledExpr c)
            {
                return ErrorOf(outcome);
            }
            compiled[i] = c;
        }

        return node.Function switch
        {
            ExprFunction.Add or ExprFunction.Sub or ExprFunction.Mul => CompileArithmetic(node.Function, compiled, path),
            ExprFunction.Neg => CompileNeg(compiled[0], path),
            ExprFunction.Div => CompileDiv(compiled, path),
            ExprFunction.IntDiv or ExprFunction.Mod => CompileWholeDivision(node.Function, compiled, path),
            ExprFunction.Abs => CompileAbs(compiled[0], path),
            ExprFunction.Round => CompileRound(compiled, path),
            ExprFunction.Floor or ExprFunction.Ceil => CompileFloorCeil(node.Function, compiled[0], path),
            ExprFunction.Least or ExprFunction.Greatest => CompileLeastGreatest(node.Function, compiled, path, scope),
            ExprFunction.If => CompileIf(compiled, path, scope),
            ExprFunction.Coalesce => CompileCoalesce(compiled, path, scope),
            ExprFunction.Concat => CompileConcat(compiled, path),
            ExprFunction.Length => CompileTextUnary(compiled[0], path, op, static s => $"length({s})", ExprType.Whole),
            ExprFunction.Trim => CompileTextUnary(compiled[0], path, op, static s => $"trim({s})", ExprType.Text),
            ExprFunction.Substring => CompileSubstring(compiled, path),
            ExprFunction.Year or ExprFunction.Month or ExprFunction.Day or ExprFunction.Hour or ExprFunction.Minute or ExprFunction.Weekday =>
                CompileDatePart(node.Function, compiled, args, path, scope),
            ExprFunction.DateTrunc => CompileDateTrunc(compiled, args, path, scope),
            ExprFunction.DateAdd => CompileDateAdd(compiled, args, path, scope),
            ExprFunction.DateDiff => CompileDateDiff(compiled, args, path, scope),
            ExprFunction.Now => CompileNow(scope),
            ExprFunction.Size => CompileSize(compiled[0], path),
            ExprFunction.TypeOf => CompileTypeOf(compiled[0]),
            _ => throw new UnreachableException(),
        };
    }

    private static (int Min, int Max) ExpectedArity(ExprFunction function) => function switch
    {
        ExprFunction.Add or ExprFunction.Mul or ExprFunction.Concat => (2, 32),
        ExprFunction.Least or ExprFunction.Greatest or ExprFunction.Coalesce => (2, 32),
        ExprFunction.Sub or ExprFunction.Div or ExprFunction.IntDiv or ExprFunction.Mod => (2, 2),
        ExprFunction.Neg or ExprFunction.Abs or ExprFunction.Floor or ExprFunction.Ceil => (1, 1),
        ExprFunction.Length or ExprFunction.Trim or ExprFunction.Size or ExprFunction.TypeOf => (1, 1),
        ExprFunction.Round => (1, 2),
        ExprFunction.If => (3, 3),
        ExprFunction.Substring => (2, 3),
        ExprFunction.Year or ExprFunction.Month or ExprFunction.Day or ExprFunction.Hour or ExprFunction.Minute or ExprFunction.Weekday => (1, 2),
        ExprFunction.DateTrunc => (2, 3),
        ExprFunction.DateAdd => (3, 3),
        ExprFunction.DateDiff => (3, 3),
        ExprFunction.Now => (0, 0),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome CompileArithmetic(ExprFunction function, CompiledExpr[] args, string path)
    {
        var op = function.ToString();
        var symbol = function switch
        {
            ExprFunction.Add => " + ",
            ExprFunction.Sub => " - ",
            ExprFunction.Mul => " * ",
            _ => throw new UnreachableException(),
        };
        var resultType = ExprType.Whole;
        var parts = new string[args.Length];
        var operands = new CompiledExpr[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var numeric = AsNumber(args[i], $"{path}.args[{i}]", op);
            if (numeric is not CompiledExpr n)
            {
                return ErrorOf(numeric);
            }
            resultType = (resultType, n.Type) switch
            {
                (_, ExprType.Null) => resultType,
                (ExprType.Number, _) or (_, ExprType.Number) => ExprType.Number,
                (ExprType.Real, _) or (_, ExprType.Real) => ExprType.Real,
                _ => ExprType.Whole,
            };
            parts[i] = n.Sql;
            operands[i] = n;
        }

        var sql = $"({string.Join(symbol, parts)})";
        return resultType switch
        {
            ExprType.Whole => new CompiledExpr(sql, ExprType.Whole, Unsealed: true),
            ExprType.Real => new CompiledExpr($"({string.Join(symbol, operands.Select(static o => $"CAST({Seal(o).Sql} AS REAL)"))})", ExprType.Real),
            ExprType.Number => new CompiledExpr(GuardWhole(symbol, [.. operands.Select(static o => Seal(o).Sql)]), ExprType.Number),
            ExprType.Null or ExprType.Any or ExprType.Text or ExprType.Bool or ExprType.DateTime => new CompiledExpr(sql, resultType),
            _ => throw new UnreachableException(),
        };
    }

    private static string GuardWhole(string symbol, string[] operands)
    {
        var names = new string[operands.Length];
        var inputs = new string[operands.Length];
        var checks = new string[operands.Length];
        for (var i = 0; i < operands.Length; i++)
        {
            names[i] = $"_xa{i}";
            inputs[i] = $"{operands[i]} AS _xa{i}";
            checks[i] = $"typeof(_xa{i}) = 'integer'";
        }

        var result = operands.Length == 1 ? $"({symbol}{names[0]})" : $"({string.Join(symbol, names)})";
        return $"(SELECT CASE WHEN typeof(_xr) = 'real' AND {string.Join(" AND ", checks)} THEN {OverflowSql} ELSE _xr END FROM (SELECT {result} AS _xr, {string.Join(", ", names)} FROM (SELECT {string.Join(", ", inputs)})))";
    }

    private static ExprOutcome CompileNeg(CompiledExpr arg, string path)
    {
        var numeric = AsNumber(arg, $"{path}.args[0]", "Neg");
        return numeric switch
        {
            CompiledExpr n when n.Type == ExprType.Number => new CompiledExpr(GuardWhole("- ", [Seal(n).Sql]), ExprType.Number),
            CompiledExpr n => new CompiledExpr($"(- {n.Sql})", n.Type, Unsealed: n.Type == ExprType.Whole),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileDiv(CompiledExpr[] args, string path)
    {
        if (AsNumber(args[0], $"{path}.args[0]", "Div") is not CompiledExpr a)
        {
            return ErrorOf(AsNumber(args[0], $"{path}.args[0]", "Div"));
        }
        if (AsNumber(args[1], $"{path}.args[1]", "Div") is not CompiledExpr b)
        {
            return ErrorOf(AsNumber(args[1], $"{path}.args[1]", "Div"));
        }
        return new CompiledExpr($"(CAST({a.Sql} AS REAL) / NULLIF({b.Sql}, 0))", ExprType.Real);
    }

    private static ExprOutcome CompileWholeDivision(ExprFunction function, CompiledExpr[] args, string path)
    {
        var op = function.ToString();
        if (AsWhole(args[0], $"{path}.args[0]", op) is not CompiledExpr a)
        {
            return ErrorOf(AsWhole(args[0], $"{path}.args[0]", op));
        }
        if (AsWhole(args[1], $"{path}.args[1]", op) is not CompiledExpr b)
        {
            return ErrorOf(AsWhole(args[1], $"{path}.args[1]", op));
        }
        return function == ExprFunction.IntDiv
            ? new CompiledExpr($"({a.Sql} / NULLIF({b.Sql}, 0))", ExprType.Whole, Unsealed: true)
            : new CompiledExpr($"({a.Sql} % NULLIF({b.Sql}, 0))", ExprType.Whole);
    }

    private static ExprOutcome CompileAbs(CompiledExpr arg, string path)
    {
        var numeric = AsNumber(arg, $"{path}.args[0]", "Abs");
        return numeric switch
        {
            CompiledExpr n => new CompiledExpr($"abs({n.Sql})", n.Type),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileRound(CompiledExpr[] args, string path)
    {
        if (AsNumber(args[0], $"{path}.args[0]", "Round") is not CompiledExpr value)
        {
            return ErrorOf(AsNumber(args[0], $"{path}.args[0]", "Round"));
        }
        var digits = 0L;
        if (args.Length == 2)
        {
            if (args[1].Literal is not { ValueKind: JsonValueKind.Number } lit || !lit.TryGetInt64(out digits) || digits is < 0 or > 15)
            {
                return ExprError($"{path}.args[1]", "Round takes the number of decimals as a Whole value from 0 to 15.");
            }
        }
        return value.Type == ExprType.Whole
            ? value
            : new CompiledExpr($"round({value.Sql}, {digits})", ExprType.Real);
    }

    private static ExprOutcome CompileFloorCeil(ExprFunction function, CompiledExpr arg, string path)
    {
        var op = function.ToString();
        if (AsNumber(arg, $"{path}.args[0]", op) is not CompiledExpr n)
        {
            return ErrorOf(AsNumber(arg, $"{path}.args[0]", op));
        }
        if (n.Type == ExprType.Whole)
        {
            return n;
        }
        var step = function == ExprFunction.Floor
            ? "CAST(_xv AS INTEGER) - (_xv < CAST(_xv AS INTEGER))"
            : "CAST(_xv AS INTEGER) + (_xv > CAST(_xv AS INTEGER))";
        return new CompiledExpr(
            $"(SELECT CASE WHEN _xv IS NULL THEN NULL WHEN _xv >= 9.2233720368547758e18 OR _xv < -9.2233720368547758e18 THEN {OverflowSql} ELSE {step} END FROM (SELECT {n.Sql} AS _xv))",
            ExprType.Whole);
    }

    private static ExprOutcome CompileTextUnary(CompiledExpr arg, string path, string op, Func<string, string> build, ExprType result)
    {
        var text = AsText(arg, $"{path}.args[0]", op);
        return text switch
        {
            CompiledExpr t => new CompiledExpr(build(t.Sql), result),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileConcat(CompiledExpr[] args, string path)
    {
        var parts = new string[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Type is ExprType.Whole)
            {
                parts[i] = $"COALESCE(CAST({arg.Sql} AS TEXT), '')";
                continue;
            }
            if (AsText(arg, $"{path}.args[{i}]", "Concat") is not CompiledExpr t)
            {
                return ExprError($"{path}.args[{i}]", $"Concat joins Text and Whole values; this is {TypeName(arg.Type)}.");
            }
            parts[i] = $"COALESCE({t.Sql}, '')";
        }
        return new CompiledExpr($"({string.Join(" || ", parts)})", ExprType.Text);
    }

    private static ExprOutcome CompileSubstring(CompiledExpr[] args, string path)
    {
        if (AsText(args[0], $"{path}.args[0]", "Substring") is not CompiledExpr text)
        {
            return ErrorOf(AsText(args[0], $"{path}.args[0]", "Substring"));
        }
        if (AsWhole(args[1], $"{path}.args[1]", "Substring") is not CompiledExpr start)
        {
            return ErrorOf(AsWhole(args[1], $"{path}.args[1]", "Substring"));
        }
        if (args.Length == 2)
        {
            return new CompiledExpr($"substr({text.Sql}, max({start.Sql}, 1))", ExprType.Text);
        }
        if (AsWhole(args[2], $"{path}.args[2]", "Substring") is not CompiledExpr length)
        {
            return ErrorOf(AsWhole(args[2], $"{path}.args[2]", "Substring"));
        }
        return new CompiledExpr($"substr({text.Sql}, max({start.Sql}, 1), max({length.Sql}, 0))", ExprType.Text);
    }

    private static ExprOutcome CompileNow(ExprScope scope)
    {
        scope.Counter.UsesClock = true;
        var name = AddParameter(scope, FormatTimestamp(TimeProvider.System.GetUtcNow()), out _);
        return new CompiledExpr(name, ExprType.DateTime);
    }

    private static ExprOutcome CompileSize(CompiledExpr arg, string path) => arg.Type switch
    {
        ExprType.Text => new CompiledExpr($"length({arg.Sql})", ExprType.Whole),
        ExprType.Null => new CompiledExpr("NULL", ExprType.Whole),
        ExprType.Any when arg.JsonType is { } jt => new CompiledExpr(
            $"CASE {jt} WHEN 'array' THEN json_array_length({arg.Sql}) WHEN 'object' THEN (SELECT count(*) FROM json_each({arg.Sql})) WHEN 'text' THEN length({arg.Sql}) END",
            ExprType.Whole),
        ExprType.Any => ExprError($"{path}.args[0]", "Size needs a field holding a list, an object or text."),
        ExprType.Whole or ExprType.Real or ExprType.Number or ExprType.Bool or ExprType.DateTime =>
            ExprError($"{path}.args[0]", $"Size needs a list, an object or text; this is {TypeName(arg.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome CompileTypeOf(CompiledExpr arg)
    {
        if (arg.Type == ExprType.Any && arg.JsonType is { } jt)
        {
            return new CompiledExpr(
                $"COALESCE(CASE {jt} WHEN 'null' THEN 'null' WHEN 'integer' THEN 'whole' WHEN 'real' THEN 'real' WHEN 'true' THEN 'bool' WHEN 'false' THEN 'bool' WHEN 'text' THEN 'text' WHEN 'array' THEN 'array' WHEN 'object' THEN 'object' END, 'missing')",
                ExprType.Text);
        }
        var known = arg.Type switch
        {
            ExprType.Text => "'text'",
            ExprType.Whole => "'whole'",
            ExprType.Real => "'real'",
            ExprType.Bool => "'bool'",
            ExprType.DateTime => "'text'",
            ExprType.Number => $"CASE typeof({arg.Sql}) WHEN 'integer' THEN 'whole' ELSE 'real' END",
            ExprType.Any => $"CASE typeof({arg.Sql}) WHEN 'integer' THEN 'whole' ELSE typeof({arg.Sql}) END",
            ExprType.Null => "'null'",
            _ => throw new UnreachableException(),
        };
        return new CompiledExpr($"CASE WHEN {arg.Sql} IS NULL THEN 'missing' ELSE {known} END", ExprType.Text);
    }
}
