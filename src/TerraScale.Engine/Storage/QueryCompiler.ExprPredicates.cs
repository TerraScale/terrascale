using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private static CompileFragmentOutcome CompileArgsNode(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        var scope = new ExprScope(schema, allCollections, alias, parameters, counter);
        var outcome = CompileArgsPredicate(node.Op, node.Args ?? [], "args", scope, depth);
        return outcome switch
        {
            CompiledExpr expr => new CompiledSql(expr.Sql),
            QueryCompileError err => err,
        };
    }

    private static CompileFragmentOutcome CompileShortFormExpression(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        if (string.IsNullOrWhiteSpace(node.Field))
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a field.");
        }
        List<ExprNode> args = [ExprNode.FieldRef(node.Field)];
        if (node.Op == FilterOperator.Between)
        {
            if (node.Value is not { ValueKind: JsonValueKind.Array } range || range.GetArrayLength() != 2)
            {
                return new QueryCompileError("Between requires a value of two items: [low, high].");
            }
            args.Add(ExprNode.Literal(range[0]));
            args.Add(ExprNode.Literal(range[1]));
        }
        return CompileArgsNode(schema, node with { Args = args }, allCollections, alias, parameters, counter, depth);
    }

    private static ExprOutcome CompileArgsPredicate(FilterOperator op, IReadOnlyList<ExprNode> args, string path, ExprScope scope, int depth)
    {
        var name = op.ToString();
        (int Min, int Max) arity = op switch
        {
            FilterOperator.And or FilterOperator.Or => (1, QueryLimits.MaxFilterNodes),
            FilterOperator.Not or FilterOperator.IsNull or FilterOperator.Exists or FilterOperator.IsEmpty => (1, 1),
            FilterOperator.Between => (3, 3),
            FilterOperator.Eq or FilterOperator.Neq or FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte => (2, 2),
            FilterOperator.In or FilterOperator.NotIn or FilterOperator.ArrayContains => (2, 2),
            FilterOperator.Contains or FilterOperator.IContains or FilterOperator.StartsWith or FilterOperator.EndsWith => (2, 2),
            FilterOperator.Relation => (0, -1),
            _ => throw new UnreachableException(),
        };
        if (arity.Max < 0)
        {
            return ExprError(path, $"{name} does not take 'args'; use relationName and relationFilter.");
        }
        if (args.Count < arity.Min || args.Count > arity.Max)
        {
            return ExprError(path, $"{name} takes {(arity.Min == arity.Max ? $"{arity.Min}" : $"at least {arity.Min}")} argument(s); it has {args.Count}.");
        }

        if (op is FilterOperator.In or FilterOperator.NotIn)
        {
            return CompileExprMembership(op, args, path, scope, depth);
        }
        if (op == FilterOperator.Exists || op == FilterOperator.ArrayContains)
        {
            return CompileFieldOnlyPredicate(op, args, path, scope);
        }

        var compiled = new CompiledExpr[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var outcome = CompileExpr(args[i], $"{path}[{i}]", scope, depth + 1);
            if (outcome is not CompiledExpr c)
            {
                return ErrorOf(outcome);
            }
            compiled[i] = c;
        }

        return op switch
        {
            FilterOperator.And or FilterOperator.Or => CompileExprJunction(op, compiled, path),
            FilterOperator.Not => AsBool(compiled[0], $"{path}[0]", name) switch
            {
                CompiledExpr b => new CompiledExpr($"COALESCE(NOT ({b.Sql}), 1)", ExprType.Bool),
                QueryCompileError err => err,
            },
            FilterOperator.IsNull => new CompiledExpr($"({compiled[0].Sql} IS NULL)", ExprType.Bool),
            FilterOperator.IsEmpty => CompileIsEmpty(compiled[0], path),
            FilterOperator.Between => CompileBetween(compiled, path, scope),
            FilterOperator.Eq or FilterOperator.Neq or FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte =>
                CompileExprCompare(op, compiled[0], compiled[1], path, scope),
            FilterOperator.Contains or FilterOperator.IContains or FilterOperator.StartsWith or FilterOperator.EndsWith =>
                CompileExprText(op, compiled, path),
            _ => throw new UnreachableException(),
        };
    }

    private static ExprOutcome CompileExprJunction(FilterOperator op, CompiledExpr[] args, string path)
    {
        var parts = new string[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            if (AsBool(args[i], $"{path}[{i}]", op.ToString()) is not CompiledExpr b)
            {
                return ErrorOf(AsBool(args[i], $"{path}[{i}]", op.ToString()));
            }
            parts[i] = $"({b.Sql})";
        }
        return new CompiledExpr($"({string.Join(op == FilterOperator.And ? " AND " : " OR ", parts)})", ExprType.Bool);
    }

    private static ExprOutcome CompileFieldOnlyPredicate(FilterOperator op, IReadOnlyList<ExprNode> args, string path, ExprScope scope)
    {
        if (args[0] is not { Kind: ExprKind.Field, Field: { } fieldPath })
        {
            return ExprError($"{path}[0]", $"{op} needs a field as its first argument.");
        }
        var resolved = SchemaCompiler.ResolveFieldExpression(scope.Schema, fieldPath, scope.Alias);
        if (resolved is not FieldExpression field)
        {
            return resolved switch
            {
                FieldPathError err => ExprError($"{path}[0]", err.Message),
                FieldExpression => ExprError($"{path}[0]", $"Field '{fieldPath}' could not be resolved."),
            };
        }
        var wrappedFieldSql = WrapJsonExtract(field.Sql, scope.Counter.Compiled);
        CompileFragmentOutcome fragment;
        if (op == FilterOperator.Exists)
        {
            fragment = CompileExists(new FilterNode(FilterOperator.Exists, fieldPath), wrappedFieldSql);
        }
        else
        {
            if (args[1] is not { Kind: ExprKind.Value, Value: { } literal })
            {
                return ExprError($"{path}[1]", "ArrayContains needs a value as its second argument.");
            }
            fragment = CompileArrayContains(wrappedFieldSql, literal, scope.Parameters, scope.Counter);
        }
        return fragment switch
        {
            CompiledSql sql => new CompiledExpr($"({sql.Sql})", ExprType.Bool),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileIsEmpty(CompiledExpr arg, string path) => arg.Type switch
    {
        ExprType.Text => new CompiledExpr($"({arg.Sql} = '')", ExprType.Bool),
        ExprType.Any when arg.JsonType is { } jt => new CompiledExpr(
            $"(CASE {jt} WHEN 'array' THEN json_array_length({arg.Sql}) = 0 WHEN 'object' THEN {arg.Sql} = '{{}}' WHEN 'text' THEN {arg.Sql} = '' ELSE 0 END)",
            ExprType.Bool),
        ExprType.Any => ExprError($"{path}[0]", "IsEmpty needs a field holding a list, an object or text."),
        ExprType.Null => new CompiledExpr("0", ExprType.Bool),
        ExprType.Whole or ExprType.Real or ExprType.Number or ExprType.Bool or ExprType.DateTime =>
            ExprError($"{path}[0]", $"IsEmpty needs a list, an object or text; this is {TypeName(arg.Type)}."),
        _ => throw new UnreachableException(),
    };

    private static ExprOutcome CompileBetween(CompiledExpr[] args, string path, ExprScope scope)
    {
        var low = CompileExprCompare(FilterOperator.Gte, args[0], args[1], path, scope);
        if (low is not CompiledExpr lo)
        {
            return ErrorOf(low);
        }
        var high = CompileExprCompare(FilterOperator.Lte, args[0], args[2], path, scope);
        return high switch
        {
            CompiledExpr hi => new CompiledExpr($"({lo.Sql} AND {hi.Sql})", ExprType.Bool),
            QueryCompileError err => err,
        };
    }

    private static string ClassSql(CompiledExpr e) =>
        e.JsonType is { } jt
            ? $"CASE {jt} WHEN 'integer' THEN 'n' WHEN 'real' THEN 'n' WHEN 'true' THEN 'b' WHEN 'false' THEN 'b' ELSE {jt} END"
            : $"CASE typeof({e.Sql}) WHEN 'integer' THEN 'n' WHEN 'real' THEN 'n' ELSE typeof({e.Sql}) END";

    private static ExprOutcome CompileExprCompare(FilterOperator op, CompiledExpr a, CompiledExpr b, string path, ExprScope scope)
    {
        var name = op.ToString();
        var ordering = op is FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte;
        var symbol = op switch
        {
            FilterOperator.Eq => "=",
            FilterOperator.Neq => "<>",
            FilterOperator.Gt => ">",
            FilterOperator.Gte => ">=",
            FilterOperator.Lt => "<",
            FilterOperator.Lte => "<=",
            _ => throw new UnreachableException(),
        };

        if (a.Type == ExprType.Null || b.Type == ExprType.Null)
        {
            var other = a.Type == ExprType.Null ? b : a;
            return op switch
            {
                FilterOperator.Eq => new CompiledExpr($"({other.Sql} IS NULL)", ExprType.Bool),
                FilterOperator.Neq => new CompiledExpr($"({other.Sql} IS NOT NULL)", ExprType.Bool),
                _ => ExprError(path, $"{name} cannot compare with null; use IsNull."),
            };
        }

        if (a.Type == ExprType.Any && b.Type == ExprType.Any)
        {
            var same = $"({ClassSql(a)}) = ({ClassSql(b)})";
            return op switch
            {
                FilterOperator.Eq => new CompiledExpr($"({a.Sql} = {b.Sql} AND {same})", ExprType.Bool),
                FilterOperator.Neq => new CompiledExpr($"COALESCE(NOT ({a.Sql} = {b.Sql} AND {same}), 1)", ExprType.Bool),
                _ => new CompiledExpr($"({same} AND {a.Sql} {symbol} {b.Sql})", ExprType.Bool),
            };
        }

        var unified = UnifyPair(a, b, path, name, scope);
        if (unified is not { } pair)
        {
            return ExprError(path, $"{name} compares {TypeName(a.Type)} with {TypeName(b.Type)}; both sides need the same type.");
        }
        if (ordering && pair.Left.Type == ExprType.Bool)
        {
            return ExprError(path, $"{name} cannot order Bool values; use Eq or Neq.");
        }
        return op == FilterOperator.Neq
            ? new CompiledExpr($"COALESCE({pair.Left.Sql} <> {pair.Right.Sql}, 1)", ExprType.Bool)
            : new CompiledExpr($"({pair.Left.Sql} {symbol} {pair.Right.Sql})", ExprType.Bool);
    }

    private static (CompiledExpr Left, CompiledExpr Right)? UnifyPair(CompiledExpr a, CompiledExpr b, string path, string op, ExprScope scope)
    {
        var target = a.Type == ExprType.Any ? b.Type : a.Type;
        if (IsNumeric(a.Type) && IsNumeric(b.Type))
        {
            return (a, b);
        }
        if (Coerce(a, target, path, op, scope) is CompiledExpr left && Coerce(b, target, path, op, scope) is CompiledExpr right)
        {
            return (left, right);
        }
        if (a.Type == ExprType.DateTime || b.Type == ExprType.DateTime)
        {
            if (AsDateTime(a, path, op, scope) is CompiledExpr l && AsDateTime(b, path, op, scope) is CompiledExpr r)
            {
                return (l, r);
            }
        }
        return null;
    }

    private static ExprOutcome Coerce(CompiledExpr e, ExprType target, string path, string op, ExprScope scope)
    {
        if (e.Type == target)
        {
            return e;
        }
        return target switch
        {
            ExprType.Whole or ExprType.Real or ExprType.Number => AsNumber(e, path, op),
            ExprType.Text => AsText(e, path, op),
            ExprType.Bool => AsBool(e, path, op),
            ExprType.DateTime => AsDateTime(e, path, op, scope),
            ExprType.Null or ExprType.Any => e,
            _ => throw new UnreachableException(),
        };
    }

    private static ExprOutcome UnifyAll(CompiledExpr[] args, string path, string op, ExprScope scope, out CompiledExpr[] unified)
    {
        unified = args;
        var target = ExprType.Null;
        for (var i = 0; i < args.Length; i++)
        {
            var t = args[i].Type;
            if (t == ExprType.Null || (t == ExprType.Any && target != ExprType.Null))
            {
                continue;
            }
            if (target is ExprType.Null or ExprType.Any || target == t)
            {
                target = t;
            }
            else if (IsNumeric(target) && IsNumeric(t))
            {
                target = target == ExprType.Number || t == ExprType.Number ? ExprType.Number : ExprType.Real;
            }
            else if ((target, t) is (ExprType.DateTime, ExprType.Text) or (ExprType.Text, ExprType.DateTime))
            {
                target = ExprType.DateTime;
            }
            else
            {
                return ExprError($"{path}.args[{i}]", $"{op} needs values of one type; {TypeName(t)} does not match {TypeName(target)}.");
            }
        }

        var result = new CompiledExpr[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var coerced = IsNumeric(target) && IsNumeric(args[i].Type)
                ? args[i]
                : Coerce(args[i], target, $"{path}.args[{i}]", op, scope);
            if (coerced is not CompiledExpr c)
            {
                return ErrorOf(coerced);
            }
            result[i] = target == ExprType.Real && c.Type == ExprType.Whole ? c with { Sql = $"CAST({c.Sql} AS REAL)", Type = ExprType.Real } : c;
        }
        unified = result;
        return new CompiledExpr(string.Empty, target);
    }

    private static ExprOutcome CompileLeastGreatest(ExprFunction function, CompiledExpr[] args, string path, ExprScope scope)
    {
        var op = function.ToString();
        var typing = UnifyAll(args, path, op, scope, out var unified);
        if (typing is not CompiledExpr t)
        {
            return ErrorOf(typing);
        }
        if (t.Type == ExprType.Bool)
        {
            return ExprError(path, $"{op} cannot order Bool values.");
        }
        var fn = function == ExprFunction.Least ? "min" : "max";
        return new CompiledExpr($"{fn}({string.Join(", ", unified.Select(static u => u.Sql))})", t.Type);
    }

    private static ExprOutcome CompileIf(CompiledExpr[] args, string path, ExprScope scope)
    {
        if (AsBool(args[0], $"{path}.args[0]", "If") is not CompiledExpr cond)
        {
            return ErrorOf(AsBool(args[0], $"{path}.args[0]", "If"));
        }
        var typing = UnifyAll(args[1..], path, "If", scope, out var unified);
        return typing switch
        {
            CompiledExpr t => new CompiledExpr($"(CASE WHEN {cond.Sql} THEN {unified[0].Sql} ELSE {unified[1].Sql} END)", t.Type),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileCoalesce(CompiledExpr[] args, string path, ExprScope scope)
    {
        var typing = UnifyAll(args, path, "Coalesce", scope, out var unified);
        return typing switch
        {
            CompiledExpr t => new CompiledExpr($"COALESCE({string.Join(", ", unified.Select(static u => u.Sql))})", t.Type),
            QueryCompileError err => err,
        };
    }

    private static ExprOutcome CompileExprText(FilterOperator op, CompiledExpr[] args, string path)
    {
        var name = op.ToString();
        if (AsText(args[0], $"{path}[0]", name) is not CompiledExpr a)
        {
            return ErrorOf(AsText(args[0], $"{path}[0]", name));
        }
        if (AsText(args[1], $"{path}[1]", name) is not CompiledExpr b)
        {
            return ErrorOf(AsText(args[1], $"{path}[1]", name));
        }
        var sql = op switch
        {
            FilterOperator.Contains => $"(instr({a.Sql}, {b.Sql}) > 0)",
            FilterOperator.IContains => $"(instr(lower({a.Sql}), lower({b.Sql})) > 0)",
            FilterOperator.StartsWith => $"(substr({a.Sql}, 1, length({b.Sql})) = {b.Sql})",
            FilterOperator.EndsWith => $"(length({a.Sql}) >= length({b.Sql}) AND substr({a.Sql}, length({a.Sql}) - length({b.Sql}) + 1) = {b.Sql})",
            _ => throw new UnreachableException(),
        };
        return new CompiledExpr(sql, ExprType.Bool);
    }

    private static ExprOutcome CompileExprMembership(FilterOperator op, IReadOnlyList<ExprNode> args, string path, ExprScope scope, int depth)
    {
        if (args[1] is not { Kind: ExprKind.Value, Value: { ValueKind: JsonValueKind.Array } list })
        {
            return ExprError($"{path}[1]", $"{op} needs a list value as its second argument: {{\"value\":[...]}}.");
        }
        var count = list.GetArrayLength();
        if (count > QueryLimits.MaxInValues)
        {
            return ExprError($"{path}[1]", $"{op} takes at most {QueryLimits.MaxInValues} values; it has {count}.");
        }
        var left = CompileExpr(args[0], $"{path}[0]", scope, depth + 1);
        if (left is not CompiledExpr value)
        {
            return ErrorOf(left);
        }

        var kind = JsonValueKind.Undefined;
        foreach (var item in list.EnumerateArray())
        {
            var itemKind = item.ValueKind is JsonValueKind.True or JsonValueKind.False ? JsonValueKind.True : item.ValueKind;
            if (itemKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True))
            {
                return ExprError($"{path}[1]", $"{op} values must be text, numbers or booleans; null is matched with IsNull.");
            }
            if (kind != JsonValueKind.Undefined && kind != itemKind)
            {
                return ExprError($"{path}[1]", $"{op} values must all have one type.");
            }
            kind = itemKind;
        }

        var target = kind switch
        {
            JsonValueKind.String => value.Type == ExprType.DateTime ? ExprType.DateTime : ExprType.Text,
            JsonValueKind.Number => ExprType.Number,
            JsonValueKind.True => ExprType.Bool,
            JsonValueKind.Undefined => value.Type,
            _ => throw new UnreachableException(),
        };
        var coerced = target == ExprType.Number ? AsNumber(value, $"{path}[0]", op.ToString()) : Coerce(value, target, $"{path}[0]", op.ToString(), scope);
        if (coerced is not CompiledExpr subject)
        {
            return ErrorOf(coerced);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in list.EnumerateArray())
            {
                if (target == ExprType.DateTime)
                {
                    if (!TryNormalizeTimestamp(item.GetString(), out var stamp))
                    {
                        return ExprError($"{path}[1]", $"'{item.GetString()}' is not an ISO-8601 date-time.");
                    }
                    writer.WriteStringValue(stamp);
                }
                else
                {
                    item.WriteTo(writer);
                }
            }
            writer.WriteEndArray();
        }

        var name = AddParameter(scope, Encoding.UTF8.GetString(buffer.ToArray()), out _);
        var inner = $"(SELECT value FROM json_each({name}))";
        return op == FilterOperator.In
            ? new CompiledExpr($"({subject.Sql} IN {inner})", ExprType.Bool)
            : new CompiledExpr($"COALESCE({subject.Sql} NOT IN {inner}, 1)", ExprType.Bool);
    }
}
