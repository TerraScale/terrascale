using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public async ValueTask<DatabaseDirectoryListOutcome> ResolveDatabaseHandlesAsync(
        string projectId,
        IReadOnlyList<string> names,
        bool includeSystem,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        if (names.Count > MaxResolveHandles)
        {
            return new SystemValidation($"At most {MaxResolveHandles} database names can be resolved at once.");
        }

        var orderedUnique = new List<string>(names.Count);
        var seen = new HashSet<string>(names.Count, StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i]?.Trim() is not { Length: > 0 } name || !Identifiers.IsValidName(name))
            {
                return new SystemValidation("Every database name must match ^[a-z][a-z0-9_]{0,62}$.");
            }

            if (seen.Add(name))
            {
                orderedUnique.Add(name);
            }
        }

        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                EqFilter("project_id", projectId),
                new FilterNode(FilterOperator.In, "name", ToStringArrayElement(orderedUnique)),
            ]);
        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(Where: where, Limit: orderedUnique.Count, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => BuildResolvedSlice(projectId, orderedUnique, includeSystem, page.Items),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DatabaseDirectorySlice BuildResolvedSlice(
        string projectId,
        List<string> orderedNames,
        bool includeSystem,
        IReadOnlyList<StoredDocument> docs)
    {
        if (docs.Count == 0)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        var byName = new Dictionary<string, DatabaseInfo>(docs.Count, StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var db = ToDatabaseInfo(docs[i]);
            if (Features.UserPools.PoolNames.IsPoolDatabase(db.Name))
            {
                continue;
            }

            if (!includeSystem && (db.IsPlatform || PlatformIdentity.IsProtectedDatabase(projectId, db.Name)))
            {
                continue;
            }

            byName[db.Name] = db;
        }

        if (byName.Count == 0)
        {
            return new DatabaseDirectorySlice([], null, 0);
        }

        var items = new List<DatabaseInfo>(byName.Count);
        for (var i = 0; i < orderedNames.Count; i++)
        {
            if (byName.TryGetValue(orderedNames[i], out var db))
            {
                items.Add(db);
            }
        }

        return new DatabaseDirectorySlice(items, null, items.Count);
    }

    private ValueTask<DatabaseDirectoryListOutcome> QueryCrossTenantDirectoryAsync(
        string projectId,
        CrossTenantDirectoryMode mode,
        DatabaseDirectorySpec spec,
        CancellationToken cancellationToken)
    {
        var hasSearch = spec.Search is { Length: > 0 };
        var expectedArity = hasSearch ? 3 : 2;
        var scopeHash = DatabaseDirectoryCursorCodec.ComputeScopeHash(projectId, spec.Mode, spec.Search, spec.IncludeSystem);

        if (spec.Cursor is { } rawCursor)
        {
            return DatabaseDirectoryCursorCodec.Decode(rawCursor, scopeHash, expectedArity) switch
            {
                SystemValidation invalid => ValueTask.FromResult<DatabaseDirectoryListOutcome>(invalid),
                DecodedDirectoryCursor cursor => ExecuteCrossTenantDirectoryAsync(
                    projectId,
                    mode,
                    spec,
                    scopeHash,
                    hasSearch,
                    cursor.Keys,
                    cancellationToken),
            };
        }

        return ExecuteCrossTenantDirectoryAsync(projectId, mode, spec, scopeHash, hasSearch, null, cancellationToken);
    }

    private async ValueTask<DatabaseDirectoryListOutcome> ExecuteCrossTenantDirectoryAsync(
        string projectId,
        CrossTenantDirectoryMode mode,
        DatabaseDirectorySpec spec,
        string scopeHash,
        bool hasSearch,
        IReadOnlyList<string>? afterKeys,
        CancellationToken cancellationToken)
    {
        List<FilterNode> filters =
        [
            EqFilter("project_id", projectId),
            NotNullFilter("tenant_id"),
            new FilterNode(FilterOperator.NotIn, "name", ToStringArrayElement(ProtectedPlatformDatabaseNames)),
        ];

        if (mode.Environment is { Length: > 0 } environment)
        {
            filters.Add(EqFilter("tenant_environment", environment));
        }

        if (mode.Service is { Length: > 0 } service)
        {
            filters.Add(EqFilter("tenant_service", service));
        }

        if (mode.Template is { Length: > 0 } template)
        {
            filters.Add(EqFilter("tenant_template", template));
        }

        if (mode.Version is { } version)
        {
            filters.Add(EqFilter("tenant_version", version));
        }

        if (mode.State is { Length: > 0 } state)
        {
            filters.Add(EqFilter("tenant_state", state));
        }

        SortSpec[] sort;
        if (hasSearch)
        {
            var prefix = spec.Search!;
            var prefixUpper = prefix + DirectoryPrefixBound;
            var lower = afterKeys is not null && CompareBinary(afterKeys[0], prefix) > 0 ? afterKeys[0] : prefix;
            filters.Add(GteFilter("tenant_name", lower));
            filters.Add(LteFilter("tenant_name", prefixUpper));
            sort = CrossTenantLogicalNameSort;
            if (afterKeys is not null)
            {
                filters.Add(KeysetAfter3("tenant_name", afterKeys[0], "name", afterKeys[1], "id", afterKeys[2]));
            }
        }
        else
        {
            sort = OrdinaryDirectorySort;
            if (afterKeys is not null)
            {
                filters.Add(GtFilter("name", afterKeys[0]));
            }
        }

        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: filters),
                Sort: sort,
                Limit: spec.Limit + 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => BuildCrossTenantSlice(page.Items, spec.Limit, scopeHash, hasSearch, afterKeys is null),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static DatabaseDirectorySlice BuildCrossTenantSlice(
        IReadOnlyList<StoredDocument> docs,
        int limit,
        string scopeHash,
        bool hasSearch,
        bool isFirstPage)
    {
        var hasMore = docs.Count > limit;
        var count = hasMore ? limit : docs.Count;
        var items = new DatabaseInfo[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = ToDatabaseInfo(docs[i]);
        }

        string? nextCursor = null;
        if (hasMore && count > 0)
        {
            var last = items[^1];
            string[] cursorKeys = hasSearch
                ? [last.Tenant?.Name ?? last.Name, last.Name, last.Id]
                : [last.Name, last.Id];
            nextCursor = DatabaseDirectoryCursorCodec.Encode(scopeHash, cursorKeys);
        }

        var total = !hasMore && isFirstPage ? count : (long?)null;
        return new DatabaseDirectorySlice(items, nextCursor, total);
    }
}
