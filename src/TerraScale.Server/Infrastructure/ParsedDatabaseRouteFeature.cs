using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Infrastructure;

internal sealed class ParsedDatabaseRouteFeature
{
    private const int MaxSegments = 9;

    private static readonly SearchValues<char> KeySegmentChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    private readonly Range _projectIdRange;
    private readonly Range _databaseRange;
    private string? _projectId;
    private string? _databaseName;
    private string? _engineKey;
    private CallerIdentity _caller;
    private bool _hasCaller;
    private string? _accessProjectId;
    private ProjectAccessOutcome _accessOutcome;
    private bool _hasAccessOutcome;
    private long _responseStartedAt;

    private ParsedDatabaseRouteFeature(
        string pathValue,
        Range projectIdRange,
        bool hasProjectId,
        Range databaseRange,
        bool hasDatabase,
        bool hasMetricsDatabase,
        bool hasSegmentAfterDatabase,
        bool isCanonicalProjectsDatabase,
        bool isShortDatabase,
        bool isBucketBookmarkRoute,
        string endpointGroup,
        bool isBatchWrite,
        bool isReadOnlyPostPath,
        bool isJsonDocumentEndpoint,
        bool isCountEndpoint,
        bool isDocumentCollectionRoute,
        bool isDocumentItemRoute,
        bool isEdgeReadRoute)
    {
        PathValue = pathValue;
        _projectIdRange = projectIdRange;
        HasProjectId = hasProjectId;
        _databaseRange = databaseRange;
        HasDatabase = hasDatabase;
        HasMetricsDatabase = hasMetricsDatabase;
        HasSegmentAfterDatabase = hasSegmentAfterDatabase;
        IsCanonicalProjectsDatabase = isCanonicalProjectsDatabase;
        IsShortDatabase = isShortDatabase;
        IsBucketBookmarkRoute = isBucketBookmarkRoute;
        EndpointGroup = endpointGroup;
        IsBatchWrite = isBatchWrite;
        IsReadOnlyPostPath = isReadOnlyPostPath;
        IsJsonDocumentEndpoint = isJsonDocumentEndpoint;
        IsCountEndpoint = isCountEndpoint;
        IsDocumentCollectionRoute = isDocumentCollectionRoute;
        IsDocumentItemRoute = isDocumentItemRoute;
        IsEdgeReadRoute = isEdgeReadRoute;
    }

    public string PathValue { get; }

    public bool HasProjectId { get; }

    public bool HasDatabase { get; }

    public bool HasMetricsDatabase { get; }

    public bool HasSegmentAfterDatabase { get; }

    public bool IsCanonicalProjectsDatabase { get; }

    public bool IsShortDatabase { get; }

    public bool IsBucketBookmarkRoute { get; }

    public string EndpointGroup { get; }

    public string? EndpointKey { get; set; }

    public bool IsBatchWrite { get; }

    public bool IsReadOnlyPostPath { get; }

    public bool IsJsonDocumentEndpoint { get; }

    public bool IsCountEndpoint { get; }

    public bool IsDocumentCollectionRoute { get; }

    public bool IsDocumentItemRoute { get; }

    public bool IsEdgeReadRoute { get; }

    internal static bool IsEligibleEdgeRead(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method)
        && GetOrParse(context) is { IsEdgeReadRoute: true };

    public DatabaseInfo? ResolvedDatabase { get; set; }

    internal (EdgeReadToken Issuer, string Token, EdgeReadTokenClaims Claims)? VerifiedRead { get; set; }

    public string? AuthorizedProjectId { get; set; }

    public string? AuthorizedDatabase { get; set; }

    public long RowsRead { get; set; }

    public long RowsWritten { get; set; }

    public long ResponseStartedAt
    {
        get => Volatile.Read(ref _responseStartedAt);
        set => Volatile.Write(ref _responseStartedAt, value);
    }

    public bool HasDocumentWork { get; set; }

    internal OperationAllowance? OperationAllowance { get; set; }

    internal bool TryGetCaller(out CallerIdentity caller)
    {
        if (_hasCaller)
        {
            caller = _caller;
            return true;
        }

        caller = default;
        return false;
    }

    internal void SetCaller(CallerIdentity caller)
    {
        _caller = caller;
        _hasCaller = true;
    }

    internal bool TryGetProjectAccess(string projectId, out ProjectAccessOutcome outcome)
    {
        if (_hasAccessOutcome && string.Equals(_accessProjectId, projectId, StringComparison.Ordinal))
        {
            outcome = _accessOutcome;
            return true;
        }

        outcome = default;
        return false;
    }

    internal void SetProjectAccess(string projectId, ProjectAccessOutcome outcome)
    {
        _accessProjectId = projectId;
        _accessOutcome = outcome;
        _hasAccessOutcome = true;
    }

    internal void ClearAuthCache()
    {
        ResolvedDatabase = null;
        VerifiedRead = null;
        _hasCaller = false;
        _caller = default;
        _hasAccessOutcome = false;
        _accessProjectId = null;
        _accessOutcome = default;
    }

    internal void SetDocumentWork(long rowsRead, long rowsWritten)
    {
        RowsRead = rowsRead;
        RowsWritten = rowsWritten;
        HasDocumentWork = true;
    }

    internal static void RecordDocumentWork(HttpContext context, long rowsRead = 0, long rowsWritten = 0)
    {
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } route)
        {
            route.SetDocumentWork(rowsRead, rowsWritten);
            return;
        }

        context.Features.Set(new DocumentWork(rowsRead, rowsWritten));
    }

    public ReadOnlySpan<char> ProjectIdSpan => HasProjectId ? PathValue.AsSpan(1)[_projectIdRange] : ReadOnlySpan<char>.Empty;

    public ReadOnlySpan<char> DatabaseSpan => HasDatabase ? PathValue.AsSpan(1)[_databaseRange] : ReadOnlySpan<char>.Empty;

    public ReadOnlySpan<char> AfterDatabase => HasDatabase ? PathValue.AsSpan(1)[_databaseRange.End..] : ReadOnlySpan<char>.Empty;

    internal static ParsedDatabaseRouteFeature? GetOrParse(HttpContext context)
    {
        var pathValue = context.Request.Path.Value;
        if (string.IsNullOrEmpty(pathValue))
        {
            return null;
        }

        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } cached
            && ReferenceEquals(cached.PathValue, pathValue))
        {
            return cached;
        }

        var parsed = Parse(pathValue);
        if (parsed is not null)
        {
            context.Features.Set(parsed);
        }

        return parsed;
    }

    internal string? GetProjectId(HttpRequest request)
    {
        if (!HasProjectId)
        {
            return null;
        }

        if (_projectId is not null)
        {
            return _projectId;
        }

        var span = ProjectIdSpan;
        if (request.RouteValues.TryGetValue("projectId", out var rv)
            && rv is string existing
            && existing.AsSpan().Equals(span, StringComparison.Ordinal))
        {
            _projectId = existing;
            return existing;
        }

        _projectId = span.ToString();
        return _projectId;
    }

    internal string? GetDatabaseName(HttpRequest request)
    {
        if (!HasDatabase)
        {
            return null;
        }

        if (_databaseName is not null)
        {
            return _databaseName;
        }

        var span = DatabaseSpan;
        if (request.RouteValues.TryGetValue("database", out var rv)
            && rv is string existing
            && existing.AsSpan().Equals(span, StringComparison.Ordinal))
        {
            _databaseName = existing;
            return existing;
        }

        _databaseName = span.ToString();
        return _databaseName;
    }

    internal string GetEngineKey(HttpRequest request)
    {
        if (_engineKey is not null)
        {
            return _engineKey;
        }

        var projectId = GetProjectId(request);
        var databaseName = GetDatabaseName(request);
        if (projectId is null || databaseName is null)
        {
            return SystemStore.SystemDb;
        }

        _engineKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        return _engineKey;
    }

    internal bool TryGetCachedEngineKey(string projectId, string databaseName, [NotNullWhen(true)] out string? engineKey)
    {
        if (_engineKey is not null
            && string.Equals(_projectId, projectId, StringComparison.Ordinal)
            && string.Equals(_databaseName, databaseName, StringComparison.Ordinal))
        {
            engineKey = _engineKey;
            return true;
        }

        engineKey = null;
        return false;
    }

    internal static ParsedDatabaseRouteFeature? Parse(string value)
    {
        if (value.Length < 2 || value[0] != '/')
        {
            return null;
        }

        var firstChar = value[1];
        if (firstChar is not ('t' or 'T' or 'p' or 'P' or 'd' or 'D' or 'b' or 'B' or 'w' or 'W' or 'e' or 'E' or 'a' or 'A' or 'm' or 'M' or 'u' or 'U' or '/'))
        {
            return null;
        }

        var span = value.AsSpan(1);
        Span<Range> ranges = stackalloc Range[MaxSegments];
        var count = span.Split(ranges, '/', StringSplitOptions.RemoveEmptyEntries);
        if (count < 1)
        {
            return null;
        }

        var seg0 = span[ranges[0]];
        var last = LastSegment(span, ranges, count);
        var isReadOnlyPost = IsReadOnlyPostSegment(last);
        var isCount = last.Equals("count", StringComparison.OrdinalIgnoreCase);

        if (seg0.Equals("projects", StringComparison.OrdinalIgnoreCase))
        {
            if (count < 2)
            {
                return null;
            }

            var projectRange = ranges[1];
            if (!IsKeySegment(span[projectRange]))
            {
                return null;
            }

            var isCanonicalProjects = seg0.SequenceEqual("projects");
            var resource = ranges[2..count];
            var hasDatabase = TryGetDatabaseRange(span, resource, out var databaseRange, out var hasMetricsDatabase, out var isCanonicalDatabases);
            var hasSegmentAfterDatabase = hasDatabase && resource.Length >= 3;
            var isBucketBookmark = isCanonicalProjects && IsBucketResource(span, resource, StringComparison.Ordinal);
            return new ParsedDatabaseRouteFeature(
                value,
                projectRange,
                hasProjectId: true,
                databaseRange,
                hasDatabase,
                hasMetricsDatabase,
                hasSegmentAfterDatabase,
                isCanonicalProjectsDatabase: isCanonicalProjects && isCanonicalDatabases && hasDatabase,
                isShortDatabase: false,
                isBucketBookmarkRoute: isBucketBookmark,
                endpointGroup: EndpointGroups.ClassifySection(span, resource),
                isBatchWrite: IsBatchWriteResource(span, resource),
                isReadOnlyPostPath: isReadOnlyPost,
                isJsonDocumentEndpoint: hasDatabase && IsJsonDocumentResource(span, resource),
                isCountEndpoint: isCount,
                isDocumentCollectionRoute: hasDatabase && IsDocumentCollectionResource(span, resource),
                isDocumentItemRoute: hasDatabase && IsDocumentItemResource(span, resource),
                isEdgeReadRoute: hasDatabase && IsEdgeReadResource(span, resource));
        }

        var segments = ranges[..count];
        var isShortBucket = IsBucketResource(span, segments, StringComparison.OrdinalIgnoreCase);
        if (!ApiKeyScopePolicy.IsProjectInferredRoot(seg0))
        {
            return null;
        }

        var hasShortDatabase = TryGetDatabaseRange(span, segments, out var shortDatabaseRange, out var hasShortMetricsDatabase, out _);
        return new ParsedDatabaseRouteFeature(
            value,
            default,
            hasProjectId: false,
            shortDatabaseRange,
            hasDatabase: hasShortDatabase,
            hasMetricsDatabase: hasShortMetricsDatabase,
            hasSegmentAfterDatabase: hasShortDatabase && segments.Length >= 3,
            isCanonicalProjectsDatabase: false,
            isShortDatabase: hasShortDatabase,
            isBucketBookmarkRoute: isShortBucket,
            endpointGroup: EndpointGroups.ClassifySection(span, segments),
            isBatchWrite: IsBatchWriteResource(span, segments),
            isReadOnlyPostPath: isReadOnlyPost,
            isJsonDocumentEndpoint: hasShortDatabase && IsJsonDocumentResource(span, segments),
            isCountEndpoint: isCount,
            isDocumentCollectionRoute: hasShortDatabase && IsDocumentCollectionResource(span, segments),
            isDocumentItemRoute: hasShortDatabase && IsDocumentItemResource(span, segments),
            isEdgeReadRoute: hasShortDatabase && IsEdgeReadResource(span, segments));
    }

    private static bool IsBucketResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource, StringComparison comparison) =>
        resource.Length > 0 && path[resource[0]].Equals("buckets", comparison)
        || (resource.Length >= 3 && IsTenantBucket(path[resource[0]], path[resource[1]], path[resource[2]], comparison));

    internal static bool IsTenantBucket(ReadOnlySpan<char> root, ReadOnlySpan<char> tenantId, ReadOnlySpan<char> section, StringComparison comparison) =>
        root.Equals("tenants", comparison) && !tenantId.IsEmpty && section.Equals("buckets", comparison);

    private static ReadOnlySpan<char> LastSegment(ReadOnlySpan<char> span, ReadOnlySpan<Range> ranges, int count)
    {
        var last = span[ranges[count - 1]];
        if (count < MaxSegments)
        {
            return last;
        }

        last = last.TrimEnd('/');
        var slash = last.LastIndexOf('/');
        return slash >= 0 ? last[(slash + 1)..] : last;
    }

    private static bool IsReadOnlyPostSegment(ReadOnlySpan<char> segment) =>
        segment.Equals("query", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("search", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("vector-search", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("aggregate", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("live", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetDatabaseRange(
        ReadOnlySpan<char> path,
        ReadOnlySpan<Range> resource,
        out Range databaseRange,
        out bool hasMetricsDatabase,
        out bool isCanonicalDatabases)
    {
        if (resource.Length < 2 || !path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            databaseRange = default;
            hasMetricsDatabase = false;
            isCanonicalDatabases = false;
            return false;
        }

        var nameRange = resource[1];
        var dbSpan = path[nameRange];
        if (!IsKeySegment(dbSpan))
        {
            databaseRange = default;
            hasMetricsDatabase = false;
            isCanonicalDatabases = false;
            return false;
        }

        databaseRange = nameRange;
        hasMetricsDatabase = IsValidNameSpan(dbSpan);
        isCanonicalDatabases = path[resource[0]].SequenceEqual("databases");
        return true;
    }

    private static bool IsBatchWriteResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource) =>
        resource.Length >= 3
        && path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase)
        && (path[resource[2]].Equals("transactions", StringComparison.OrdinalIgnoreCase)
            || (resource.Length == 5
                && (path[resource[2]].Equals("queues", StringComparison.OrdinalIgnoreCase) || path[resource[2]].Equals("topics", StringComparison.OrdinalIgnoreCase))
                && path[resource[4]].Equals("batch", StringComparison.OrdinalIgnoreCase))
            || (resource.Length >= 6
                && path[resource[2]].Equals("collections", StringComparison.OrdinalIgnoreCase)
                && path[resource[4]].Equals("bulk", StringComparison.OrdinalIgnoreCase)));

    private static bool IsJsonDocumentResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource)
    {
        if (resource.Length < 3)
        {
            return false;
        }

        var sub = path[resource[2]];
        if (sub.Equals("transactions", StringComparison.OrdinalIgnoreCase))
        {
            return resource.Length == 3;
        }

        if (!sub.Equals("collections", StringComparison.OrdinalIgnoreCase) || resource.Length < 5)
        {
            return false;
        }

        var action = path[resource[4]];
        if (action.Equals("documents", StringComparison.OrdinalIgnoreCase))
        {
            return resource.Length is 5 or 6;
        }

        if (action.Equals("bulk", StringComparison.OrdinalIgnoreCase))
        {
            if (resource.Length != 6)
            {
                return false;
            }

            var bulkOp = path[resource[5]];
            return bulkOp.Equals("insert", StringComparison.OrdinalIgnoreCase)
                || bulkOp.Equals("update", StringComparison.OrdinalIgnoreCase)
                || bulkOp.Equals("delete", StringComparison.OrdinalIgnoreCase);
        }

        return resource.Length == 5
            && (action.Equals("query", StringComparison.OrdinalIgnoreCase)
                || action.Equals("aggregate", StringComparison.OrdinalIgnoreCase)
                || action.Equals("search", StringComparison.OrdinalIgnoreCase)
                || action.Equals("vector-search", StringComparison.OrdinalIgnoreCase)
                || action.Equals("count", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDocumentCollectionResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource) =>
        resource.Length == 5
        && path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase)
        && path[resource[2]].Equals("collections", StringComparison.OrdinalIgnoreCase)
        && path[resource[4]].Equals("documents", StringComparison.OrdinalIgnoreCase);

    private static bool IsDocumentItemResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource) =>
        resource.Length == 6
        && path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase)
        && path[resource[2]].Equals("collections", StringComparison.OrdinalIgnoreCase)
        && path[resource[4]].Equals("documents", StringComparison.OrdinalIgnoreCase);

    private static bool IsEdgeReadResource(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource)
    {
        if (resource.Length is not (5 or 6)
            || !path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase)
            || !path[resource[2]].Equals("collections", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var action = path[resource[4]];
        if (action.Equals("documents", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return resource.Length == 5
            && (action.Equals("count", StringComparison.OrdinalIgnoreCase)
                || action.Equals("search", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsKeySegment(ReadOnlySpan<char> segment) =>
        segment.Length is > 0 and <= 128
        && segment.IndexOfAnyExcept(KeySegmentChars) < 0;

    private static bool IsValidNameSpan(ReadOnlySpan<char> value)
    {
        if (value.Length is < 1 or > 63 || !char.IsAsciiLetterLower(value[0]))
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }
}
