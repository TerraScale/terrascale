using System.Net;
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

public readonly record struct AppDomainUnlinked;

public readonly union AppTenantResult(AppTenant, AppTenantMissing, HostingError);

public readonly union AppDomainTenantResult(AppTenant, AppDomainUnlinked, AppTenantMissing, HostingError);

public readonly union AppTenantSelection(AppTenant, HostFailure);

public sealed partial class AppTenants : IDisposable
{
    public const int MaxSlugLength = 63;
    public const int MaxCachedEntries = 4096;
    public const int MaxCachedNegativeEntries = 4096;
    public static readonly TimeSpan PositiveLifetime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NegativeLifetime = TimeSpan.FromSeconds(10);

    private enum LookupKind
    {
        ExternalId,
        Slug,
        Id,
    }

    private readonly record struct CacheKey(LookupKind Kind, string ProjectId, string Value);
    private readonly record struct DomainCacheKey(string Host, string Path);
    private readonly record struct CacheEntry(AppTenant? Tenant, long Expires);

    private enum DomainLinkKind
    {
        Unlinked,
        Linked,
    }

    private readonly record struct DomainCacheEntry(DomainLinkKind Kind, string? ProjectId, string? TenantId, long Expires);

    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly string _hostingDatabaseKey;
    private readonly Lock _lock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _positive = new();
    private readonly Dictionary<CacheKey, CacheEntry> _negative = new();
    private readonly Queue<(CacheKey Key, long Expires)> _positiveOrder = new();
    private readonly Queue<(CacheKey Key, long Expires)> _negativeOrder = new();
    private readonly Dictionary<DomainCacheKey, DomainCacheEntry> _domains = new();
    private readonly Queue<(DomainCacheKey Key, long Expires)> _domainOrder = new();
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private long _epoch;
    private long _cachedEpoch;

    public AppTenants(DocumentEngine engine, TimeProvider time)
        : this(engine, time, hostingDatabase: null)
    {
    }

    public AppTenants(DocumentEngine engine, TimeProvider time, HostingDatabase? hostingDatabase)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(time);

        _engine = engine;
        _time = time;
        _hostingDatabaseKey = hostingDatabase?.DatabaseKey ?? SystemStore.SystemDb;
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

        return ResolveAsync(new CacheKey(LookupKind.Slug, projectId, normalized), cancellationToken);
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

        return ResolveAsync(new CacheKey(LookupKind.ExternalId, projectId, normalized), cancellationToken);
    }

    public ValueTask<AppTenantResult> FromIdAsync(
        string projectId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (!IsUsableProjectId(projectId) || !Identifiers.IsValidDocumentId(tenantId))
        {
            return ValueTask.FromResult<AppTenantResult>(new AppTenantMissing());
        }

        return ResolveAsync(new CacheKey(LookupKind.Id, projectId, tenantId), cancellationToken);
    }

    public async ValueTask<AppDomainTenantResult> FromDomainAsync(
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        if (NormalizeDomainHost(host) is not { } normalizedHost || NormalizeDomainPath(path) is not { } normalizedPath)
        {
            return new AppDomainUnlinked();
        }

        var epoch = Volatile.Read(ref _epoch);
        var key = new DomainCacheKey(normalizedHost, normalizedPath);
        DomainCacheEntry entry = default;
        if (TryGetDomainCached(key, epoch, out var cached))
        {
            entry = cached;
        }
        else
        {
            var loaded = await ResolveDomainLinkAsync(normalizedHost, normalizedPath, cancellationToken).ConfigureAwait(false);
            switch (loaded)
            {
                case DomainLinkLoaded found:
                    entry = found.Entry;
                    StoreDomain(key, entry, epoch);
                    break;
                case HostingError error:
                    return error;
            }
        }

        if (entry.Kind != DomainLinkKind.Linked || entry.ProjectId is null || entry.TenantId is null)
        {
            return new AppDomainUnlinked();
        }

        var tenant = await FromIdAsync(entry.ProjectId, entry.TenantId, cancellationToken).ConfigureAwait(false);
        return tenant switch
        {
            AppTenant resolved => resolved,
            AppTenantMissing missing => missing,
            HostingError error => error,
        };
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

    public static string? NormalizeDomainHost(string? rawHost)
    {
        if (string.IsNullOrEmpty(rawHost) || rawHost.Length > 255)
        {
            return null;
        }

        var span = rawHost.AsSpan();
        foreach (var ch in span)
        {
            if (ch is <= '\u0020' or '\u007f' or ',' or '/' or '\\' or '@' or '?' or '#' or '*' or '[' or ']')
            {
                return null;
            }
        }

        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            var port = span[(colon + 1)..];
            if (port.IsEmpty || port.Length > 5)
            {
                return null;
            }

            var portValue = 0;
            for (var i = 0; i < port.Length; i++)
            {
                if (!char.IsAsciiDigit(port[i]))
                {
                    return null;
                }

                portValue = (portValue * 10) + (port[i] - '0');
            }

            if (portValue is < 1 or > 65535)
            {
                return null;
            }

            span = span[..colon];
        }

        if (span.Length > 0 && span[^1] == '.')
        {
            span = span[..^1];
        }

        if (span.IsEmpty || span.Contains('.'))
        {
            var host = new string(span).ToLowerInvariant();
            if (host.Length is 0 or > 253 || IPAddress.TryParse(host, out _) || !AppOrigins.IsValidDomain(host))
            {
                return null;
            }

            return host;
        }

        return null;
    }

    internal static bool IsSuspended(StoredDocument doc)
    {
        if (doc.Data.TryGetValue("suspended", out var suspended) && suspended.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return doc.Data.TryGetValue("status", out var status)
            && status.ValueKind == JsonValueKind.String
            && string.Equals(status.GetString(), "suspended", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct DomainLinkLoaded(DomainCacheEntry Entry);
    private readonly union DomainLinkOutcome(DomainLinkLoaded, HostingError);

    private async ValueTask<DomainLinkOutcome> ResolveDomainLinkAsync(
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        var exactClaim = await LoadClaimAsync(host, cancellationToken).ConfigureAwait(false);
        string? projectId = null;
        string? wildcardPattern = null;

        switch (exactClaim)
        {
            case ClaimFound found:
                projectId = found.ProjectId;
                break;
            case ClaimMissing:
                var dot = host.IndexOf('.');
                if (dot > 0)
                {
                    var candidate = "*" + host[dot..];
                    var wildClaim = await LoadClaimAsync(candidate, cancellationToken).ConfigureAwait(false);
                    switch (wildClaim)
                    {
                        case ClaimFound foundWild:
                            projectId = foundWild.ProjectId;
                            wildcardPattern = candidate;
                            break;
                        case ClaimMissing:
                            break;
                        case HostingError error:
                            return error;
                    }
                }

                break;
            case HostingError error:
                return error;
        }

        if (projectId is null)
        {
            return new DomainLinkLoaded(new DomainCacheEntry(DomainLinkKind.Unlinked, null, null, 0));
        }

        var hostFilter = wildcardPattern is null
            ? Eq("host", host)
            : new FilterNode(FilterOperator.In, "host", JsonSerializer.SerializeToElement(new[] { host, wildcardPattern }, HostingJson.Options));

        var where = new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), hostFilter]);
        var outcome = await _engine.QueryAsync(
            _hostingDatabaseKey,
            AppDomainStore.Routes,
            new QueryRequest(Where: where, Limit: AppDomainRules.MaxPerProject, IncludeTotal: false),
            cancellationToken).ConfigureAwait(false);

        return outcome switch
        {
            QueryResponse page => BuildDomainLink(page.Items, projectId, host, wildcardPattern, path),
            CollectionNotFound => new DomainLinkLoaded(new DomainCacheEntry(DomainLinkKind.Unlinked, null, null, 0)),
            EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static DomainLinkOutcome BuildDomainLink(
        IReadOnlyList<StoredDocument> items,
        string projectId,
        string host,
        string? wildcardPattern,
        string path)
    {
        var best = SelectBestRoute(items, projectId, host, wildcardPattern, path);
        if (best is not { TenantId: { Length: > 0 } tenantId })
        {
            return new DomainLinkLoaded(new DomainCacheEntry(DomainLinkKind.Unlinked, null, null, 0));
        }

        return new DomainLinkLoaded(new DomainCacheEntry(DomainLinkKind.Linked, projectId, tenantId, 0));
    }

    private readonly record struct ClaimFound(string ProjectId);
    private readonly record struct ClaimMissing;
    private readonly union ClaimOutcome(ClaimFound, ClaimMissing, HostingError);

    private async ValueTask<ClaimOutcome> LoadClaimAsync(string claimHost, CancellationToken cancellationToken)
    {
        var outcome = await _engine.GetDocumentAsync(
            _hostingDatabaseKey,
            AppDomainStore.Claims,
            AppDomainRules.ClaimId(claimHost),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, "host"), claimHost, StringComparison.Ordinal)
                && SystemDocuments.ReadString(doc, "project_id") is { } projectId
                && IsUsableProjectId(projectId) => new ClaimFound(projectId),
            StoredDocument => new ClaimMissing(),
            DocumentNotFound => new ClaimMissing(),
            CollectionNotFound => new ClaimMissing(),
            EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private sealed record MatchedRoute(bool IsExactHost, int PrefixLength, string? TenantId);

    private static MatchedRoute? SelectBestRoute(
        IReadOnlyList<StoredDocument> items,
        string projectId,
        string host,
        string? wildcardPattern,
        string path)
    {
        MatchedRoute? best = null;
        for (var i = 0; i < items.Count; i++)
        {
            var doc = items[i];
            if (!string.Equals(SystemDocuments.ReadString(doc, "project_id"), projectId, StringComparison.Ordinal))
            {
                continue;
            }

            var docHost = SystemDocuments.ReadString(doc, "host");
            var isExact = string.Equals(docHost, host, StringComparison.Ordinal);
            if (!isExact && (wildcardPattern is null || !string.Equals(docHost, wildcardPattern, StringComparison.Ordinal)))
            {
                continue;
            }

            var routePath = SystemDocuments.ReadString(doc, "path");
            if (string.IsNullOrEmpty(routePath) || !PathMatchesPrefix(path, routePath, out var prefixLength))
            {
                continue;
            }

            var tenantId = SystemDocuments.ReadString(doc, "tenant_id");
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                tenantId = null;
            }

            if (best is null
                || (isExact && !best.IsExactHost)
                || (isExact == best.IsExactHost && prefixLength > best.PrefixLength))
            {
                best = new MatchedRoute(isExact, prefixLength, tenantId);
            }
        }

        return best;
    }

    private static bool PathMatchesPrefix(string requestPath, string routePath, out int prefixLength)
    {
        if (routePath == "/")
        {
            prefixLength = 0;
            return true;
        }

        var trimmed = routePath.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            prefixLength = 0;
            return true;
        }

        if (requestPath.Equals(trimmed, StringComparison.Ordinal)
            || (requestPath.Length > trimmed.Length
                && requestPath.StartsWith(trimmed, StringComparison.Ordinal)
                && requestPath[trimmed.Length] == '/'))
        {
            prefixLength = trimmed.Length;
            return true;
        }

        prefixLength = -1;
        return false;
    }

    private static string? NormalizeDomainPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        if (path[0] != '/' || path.Length > 2048 || path.AsSpan().ContainsAnyInRange('\u0000', '\u001f') || path.Contains('\u007f'))
        {
            return null;
        }

        return path;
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

        var loaded = key.Kind switch
        {
            LookupKind.Slug => await QueryBySlugAsync(key.ProjectId, key.Value, cancellationToken).ConfigureAwait(false),
            LookupKind.ExternalId => await QueryByExternalIdAsync(key.ProjectId, key.Value, cancellationToken).ConfigureAwait(false),
            LookupKind.Id => await QueryByIdAsync(key.ProjectId, key.Value, cancellationToken).ConfigureAwait(false),
            _ => new AppTenantMissing(),
        };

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

    private async ValueTask<AppTenantResult> QueryByIdAsync(
        string projectId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var outcome = await _engine.GetDocumentAsync(
            SystemStore.SystemDb,
            SystemStore.TenantsCol,
            tenantId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, "project_id"), projectId, StringComparison.Ordinal)
                && SystemDocuments.ReadString(doc, "external_id") is { Length: > 0 } externalId
                && !IsSuspended(doc) => new AppTenant(doc.Id, externalId, NormalizeSlug(externalId)),
            StoredDocument => new AppTenantMissing(),
            DocumentNotFound => new AppTenantMissing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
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

    private void OnBatch(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == _hostingDatabaseKey && batch.Entries.Any(static entry => entry.Collection is HostingSchema.Users or CommittedOpBatch.CollectionInvalidated))
        {
            Interlocked.Increment(ref _membershipEpoch);
        }

        if (batch.DatabaseKey == SystemStore.SystemDb)
        {
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                if (batch.Entries[i].Collection is SystemStore.TenantsCol
                    or SystemStore.ProjectsCol
                    or CommittedOpBatch.CollectionInvalidated)
                {
                    Interlocked.Increment(ref _epoch);
                    return;
                }
            }
        }

        if (batch.DatabaseKey == _hostingDatabaseKey)
        {
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                if (batch.Entries[i].Collection is AppDomainStore.Routes
                    or AppDomainStore.Claims
                    or CommittedOpBatch.CollectionInvalidated)
                {
                    Interlocked.Increment(ref _epoch);
                    return;
                }
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (restored.DatabaseKey == SystemStore.SystemDb || restored.DatabaseKey == _hostingDatabaseKey)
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
