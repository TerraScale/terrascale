namespace TerraScale.Engine.Query;

public static class ExpressionClasses
{
    public static bool UsesClock(FilterNode? node) => node is not null && UsesClock(node, 0);

    public static bool UsesClock(AggregateRequest? request)
    {
        if (request is null)
        {
            return false;
        }
        if (UsesClock(request.Where) || UsesClock(request.Having))
        {
            return true;
        }
        if (request.GroupBy is GroupByEntries groups && groups.Expressions.Any(static e => UsesClock(e)))
        {
            return true;
        }
        return request.Metrics?.Any(static m => UsesClock(m?.Expr)) ?? false;
    }

    public static bool UsesClock(QueryRequest? request) =>
        request is not null && (UsesClock(request.Where) || UsesClock(request.Sort) || UsesClock(request.Include)
            || (request.Select is SelectEntries entries && entries.Computed.Any(static c => UsesClock(c.Expr))));

    public static bool UsesClock(SearchRequest? request) =>
        request is not null && (UsesClock(request.Where) || UsesClock(request.Include));

    public static bool UsesClock(IReadOnlyList<SortSpec>? sorts)
    {
        if (sorts is null)
        {
            return false;
        }
        for (var i = 0; i < sorts.Count; i++)
        {
            if (sorts[i]?.Expr is { } expr && UsesClock(expr))
            {
                return true;
            }
        }
        return false;
    }

    public static bool UsesClock(IReadOnlyList<IncludeSpec>? includes)
    {
        if (includes is null)
        {
            return false;
        }
        for (var i = 0; i < includes.Count; i++)
        {
            if (includes[i] is { } include && (UsesClock(include.Where) || UsesClock(include.Include)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool UsesClock(FilterNode node, int depth)
    {
        if (depth > 64)
        {
            return false;
        }
        if (node.RelationFilter is { } relation && UsesClock(relation, depth + 1))
        {
            return true;
        }
        if (node.Children is { } children)
        {
            for (var i = 0; i < children.Count; i++)
            {
                if (children[i] is { } child && UsesClock(child, depth + 1))
                {
                    return true;
                }
            }
        }
        return node.Args is { } args && AnyUsesClock(args, depth + 1);
    }

    public static bool UsesClock(ExprNode? node) => node is not null && UsesClock(node, 0);

    private static bool UsesClock(ExprNode node, int depth)
    {
        if (depth > 64)
        {
            return false;
        }
        if (node is { Kind: ExprKind.Call, Function: ExprFunction.Now })
        {
            return true;
        }
        if (node.Predicate is { } predicate && UsesClock(predicate, depth + 1))
        {
            return true;
        }
        return node.Args is { } args && AnyUsesClock(args, depth + 1);
    }

    private static bool AnyUsesClock(IReadOnlyList<ExprNode> args, int depth)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is { } arg && UsesClock(arg, depth))
            {
                return true;
            }
        }
        return false;
    }
}
