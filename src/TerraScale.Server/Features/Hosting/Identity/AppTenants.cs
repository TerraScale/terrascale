using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

public readonly record struct AppTenantMissing;

public readonly union AppTenantResult(AppTenant, AppTenantMissing, HostingError);

public readonly union AppTenantSelection(AppTenant, HostFailure);

public sealed class AppTenants : IDisposable
{
    public const int MaxSlugLength = 63;
    public const int MaxCachedEntries = 4096;
    public const int MaxCachedNegativeEntries = 4096;
    public static readonly TimeSpan PositiveLifetime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NegativeLifetime = TimeSpan.FromSeconds(10);

    private readonly record struct CacheKey(bool BySlug, string ProjectId, string Value);
    private readonly record struct CacheEntry(AppTenant? Tenant, long Expires);

    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _positive = new();
    private readonly Dictionary<CacheKey, CacheEntry> _negative = new();
    private readonly Queue<(CacheKey Key, long Expires)> _positiveOrder = new();
    private readonly Queue<(CacheKey Key, long Expires)> _negativeOrder = new();
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private long _epoch;
    private long _cachedEpoch;

    public AppTenants(DocumentEngine engine, TimeProvider time)
    {
        _engine = engine;
        _time = time;
        _local = engine.AddLocalCommitListener(OnBatch);
        _remote = engine.AddRemoteApplyListener(OnBatch);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
    }

    public ValueTask<AppTenantResult> FromSubdomainAsync(
        string projectId,
        string slug,
        CancellationToken cancellationToken)
    {
        if (!IsUsableProjectId(projectId) || NormalizeSlug(slug) is not { } normalized)
        {
            return ValueTask.FromResult<AppTenantResult>(new AppTenantMissing());
        }

        return ResolveAsync(new CacheKey(BySlug: true, projectId, normalized), cancellationToken);
    }

    public ValueTask<AppTenantResult> FromExternalIdAsync(
        string projectId,
        string externalId,
        CancellationToken cancellationToken)
    {
        if (!IsUsableProjectId(projectId) || NormalizeExternalId(externalId) is not { } normalized)
        {
            return ValueTask.FromResult<AppTenantResult>(new AppTenantMissing());
        }

        return ResolveAsync(new CacheKey(BySlug: false, projectId, normalized), cancellationToken);
    }

    public async ValueTask<AppTenantSelection> SelectAsync(
        AppInvocation invocation,
        string? externalId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var projectId = invocation.Key.ProjectId;
        if (!IsUsableProjectId(projectId))
        {
            return HostFailure.Forbidden("Tenant selection is not available for platform projects.");
        }

        var requested = string.IsNullOrWhiteSpace(externalId) ? null : externalId.Trim();
        if (invocation.Tenant is { } current)
        {
            if (requested is not null && !MatchesRequestTenant(current, requested))
            {
                return HostFailure.Forbidden("Cannot select a different tenant for this request.");
            }

            return await VerifyAndAssignAsync(invocation, current.ExternalId, current.Slug, cancellationToken).ConfigureAwait(false);
        }

        if (requested is null)
        {
            return HostFailure.Invalid("externalId is required.");
        }

        if (NormalizeExternalId(requested) is not { } validExternalId)
        {
            return HostFailure.Invalid("externalId is invalid.");
        }

        return await VerifyAndAssignAsync(invocation, validExternalId, slug: null, cancellationToken).ConfigureAwait(false);
    }

    public static string? NormalizeSlug(string? value)
    {
        if (value is not { Length: >= 1 and <= MaxSlugLength } || value[0] == '-' || value[^1] == '-')
        {
            return null;
        }

        var hasUpper = false;
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterUpper(ch))
            {
                hasUpper = true;
            }
            else if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
            {
                return null;
            }
        }

        return hasUpper ? value.ToLowerInvariant() : value;
    }

    private async ValueTask<AppTenantSelection> VerifyAndAssignAsync(
        AppInvocation invocation,
        string externalId,
        string? slug,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await FromExternalIdAsync(invocation.Key.ProjectId, externalId, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                AppTenant tenant => AssignSelected(invocation, slug is not null && tenant.Slug is null ? tenant with { Slug = slug } : tenant),
                AppTenantMissing => HostFailure.Missing("Tenant not found."),
                HostingError => HostFailure.Unavailable("Tenant lookup is temporarily unavailable."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<AppTenantResult> ResolveAsync(CacheKey key, CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _epoch);
        if (TryGetCached(key, epoch, out var cached))
        {
            return cached is { } tenant ? tenant : new AppTenantMissing();
        }

        var loaded = key.BySlug
            ? await QueryBySlugAsync(key.ProjectId, key.Value, cancellationToken).ConfigureAwait(false)
            : await QueryByExternalIdAsync(key.ProjectId, key.Value, cancellationToken).ConfigureAwait(false);

        return loaded switch
        {
            AppTenant tenant => CachePositive(key, tenant, epoch),
            AppTenantMissing missing => CacheNegative(key, missing, epoch),
            HostingError error => error,
        };
    }

    private static AppTenant AssignSelected(AppInvocation invocation, AppTenant tenant)
    {
        invocation.SelectedTenant = tenant.Id;
        return tenant;
    }

    private AppTenant CachePositive(CacheKey key, AppTenant tenant, long epoch)
    {
        Store(key, tenant, epoch);
        return tenant;
    }

    private AppTenantMissing CacheNegative(CacheKey key, AppTenantMissing missing, long epoch)
    {
        Store(key, tenant: null, epoch);
        return missing;
    }

    private async ValueTask<AppTenantResult> QueryBySlugAsync(
        string projectId,
        string slug,
        CancellationToken cancellationToken)
    {
        var exact = await QueryAsync(
            new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("external_id", slug)]),
            cancellationToken).ConfigureAwait(false);
        switch (exact)
        {
            case QueryResponse { Items.Count: > 0 } rows:
                return InterpretMatch(projectId, rows.Items, slug, ignoreCase: true);
            case QueryResponse:
                break;
            case CollectionNotFound:
                return HostingError.Storage();
            case EngineValidationFailure:
                return HostingError.Storage();
            case StorageFailure:
                return HostingError.Storage();
        }

        var fallback = await QueryAsync(
            new FilterNode(
                FilterOperator.And,
                Children:
                [
                    Eq("project_id", projectId),
                    new FilterNode(FilterOperator.IContains, "external_id", SystemDocuments.ToElement(slug)),
                    new FilterNode(
                        FilterOperator.Eq,
                        Args:
                        [
                            new ExprNode(ExprKind.Call, Function: ExprFunction.Length, Args: [ExprNode.FieldRef("external_id")]),
                            ExprNode.Literal(ToIntElement(slug.Length)),
                        ]),
                ]),
            cancellationToken).ConfigureAwait(false);
        return fallback switch
        {
            QueryResponse rows => InterpretMatch(projectId, rows.Items, slug, ignoreCase: true),
            CollectionNotFound => HostingError.Storage(),
            EngineValidationFailure => HostingError.Storage(),
            StorageFailure => HostingError.Storage(),
        };
    }

    private async ValueTask<AppTenantResult> QueryByExternalIdAsync(
        string projectId,
        string externalId,
        CancellationToken cancellationToken)
    {
        var outcome = await QueryAsync(
            new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("external_id", externalId)]),
            cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse rows => InterpretMatch(projectId, rows.Items, externalId, ignoreCase: false),
            CollectionNotFound => HostingError.Storage(),
            EngineValidationFailure => HostingError.Storage(),
            StorageFailure => HostingError.Storage(),
        };
    }

    private ValueTask<QueryDocumentsOutcome> QueryAsync(FilterNode where, CancellationToken cancellationToken) =>
        _engine.QueryAsync(
            SystemStore.SystemDb,
            SystemStore.TenantsCol,
            new QueryRequest(Where: where, Limit: 2, IncludeTotal: false),
            cancellationToken);

    private static AppTenantResult InterpretMatch(
        string projectId,
        IReadOnlyList<StoredDocument> items,
        string expected,
        bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        StoredDocument? match = null;
        string? matchExternalId = null;

        foreach (var doc in items)
        {
            if (!string.Equals(SystemDocuments.ReadString(doc, "project_id"), projectId, StringComparison.Ordinal))
            {
                continue;
            }

            if (SystemDocuments.ReadString(doc, "external_id") is not { } storedExternalId
                || !string.Equals(storedExternalId, expected, comparison))
            {
                continue;
            }

            if (match is not null)
            {
                return new AppTenantMissing();
            }

            match = doc;
            matchExternalId = storedExternalId;
        }

        if (match is null || matchExternalId is null || IsSuspended(match))
        {
            return new AppTenantMissing();
        }

        var slug = ignoreCase ? expected : NormalizeSlug(matchExternalId);
        return new AppTenant(match.Id, matchExternalId, slug);
    }

    private static bool IsSuspended(StoredDocument doc)
    {
        if (doc.Data.TryGetValue("suspended", out var suspended) && suspended.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return doc.Data.TryGetValue("status", out var status)
            && status.ValueKind == JsonValueKind.String
            && string.Equals(status.GetString(), "suspended", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesRequestTenant(AppTenant current, string requested) =>
        string.Equals(requested, current.ExternalId, StringComparison.OrdinalIgnoreCase)
        || (current.Slug is { } slug && string.Equals(requested, slug, StringComparison.OrdinalIgnoreCase));

    private static bool IsUsableProjectId(string? projectId) =>
        !string.IsNullOrWhiteSpace(projectId) && !PlatformIdentity.IsPlatformProject(projectId);

    private static string? NormalizeExternalId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length is 0 or > TenancyRules.MaxExternalIdLength
            || trimmed.AsSpan().ContainsAnyInRange('\u0000', '\u001f')
            || trimmed.Contains('\u007f'))
        {
            return null;
        }

        return trimmed;
    }

    private bool TryGetCached(CacheKey key, long epoch, out AppTenant? tenant)
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            SyncEpochLocked(epoch);
            if (_positive.TryGetValue(key, out var hit))
            {
                if (now < hit.Expires)
                {
                    tenant = hit.Tenant;
                    return true;
                }

                _positive.Remove(key);
            }

            if (_negative.TryGetValue(key, out var miss))
            {
                if (now < miss.Expires)
                {
                    tenant = null;
                    return true;
                }

                _negative.Remove(key);
            }
        }

        tenant = null;
        return false;
    }

    private void Store(CacheKey key, AppTenant? tenant, long epoch)
    {
        if (Volatile.Read(ref _epoch) != epoch)
        {
            return;
        }

        var now = _time.GetTimestamp();
        var lifetime = tenant is null ? NegativeLifetime : PositiveLifetime;
        var expires = now + (long)(lifetime.TotalSeconds * _time.TimestampFrequency);
        lock (_lock)
        {
            if (Volatile.Read(ref _epoch) != epoch)
            {
                return;
            }

            SyncEpochLocked(epoch);
            if (tenant is null)
            {
                _positive.Remove(key);
                PutLocked(_negative, _negativeOrder, key, new CacheEntry(null, expires), now, MaxCachedNegativeEntries);
            }
            else
            {
                _negative.Remove(key);
                PutLocked(_positive, _positiveOrder, key, new CacheEntry(tenant, expires), now, MaxCachedEntries);
            }
        }
    }

    private void SyncEpochLocked(long epoch)
    {
        if (_cachedEpoch == epoch)
        {
            return;
        }

        _positive.Clear();
        _negative.Clear();
        _positiveOrder.Clear();
        _negativeOrder.Clear();
        _cachedEpoch = epoch;
    }

    private static void PutLocked(
        Dictionary<CacheKey, CacheEntry> map,
        Queue<(CacheKey Key, long Expires)> order,
        CacheKey key,
        CacheEntry entry,
        long now,
        int capacity)
    {
        if (map.ContainsKey(key))
        {
            map[key] = entry;
            order.Enqueue((key, entry.Expires));
            return;
        }

        while (map.Count >= capacity && order.TryDequeue(out var oldest))
        {
            if (map.TryGetValue(oldest.Key, out var current) && current.Expires == oldest.Expires)
            {
                map.Remove(oldest.Key);
            }
        }

        if (map.Count >= capacity)
        {
            List<CacheKey>? expired = null;
            foreach (var pair in map)
            {
                if (now >= pair.Value.Expires)
                {
                    (expired ??= []).Add(pair.Key);
                }
            }

            if (expired is not null)
            {
                foreach (var old in expired)
                {
                    map.Remove(old);
                }
            }

            if (map.Count >= capacity)
            {
                map.Clear();
                order.Clear();
            }
        }

        map[key] = entry;
        order.Enqueue((key, entry.Expires));
    }

    private void OnBatch(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == SystemStore.SystemDb
            && batch.Entries.Any(static entry => entry.Collection is SystemStore.TenantsCol or SystemStore.ProjectsCol))
        {
            Interlocked.Increment(ref _epoch);
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (restored.DatabaseKey == SystemStore.SystemDb)
        {
            Interlocked.Increment(ref _epoch);
        }
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static JsonElement ToIntElement(int value)
    {
        using var doc = JsonDocument.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return doc.RootElement.Clone();
    }
}
