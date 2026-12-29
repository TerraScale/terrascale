using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed class BackgroundAppSource(
    DocumentEngine engine,
    HostingDatabase database,
    AppReleaseCache releaseCache,
    AppServingGate gate,
    BackgroundOptions options) : IBackgroundAppSource
{
    public static readonly AppPlanLimits PermissiveLimits = new(
        MaxApps: int.MaxValue,
        MemoryMb: int.MaxValue,
        Timeout: TimeSpan.FromHours(1),
        Concurrency: int.MaxValue,
        MaxUploadBytes: long.MaxValue);

    public async ValueTask<IReadOnlyList<BackgroundAppSnapshot>> ListAllAsync(CancellationToken cancellationToken)
    {
        var results = new List<BackgroundAppSnapshot>();
        string? cursor = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            var query = new QueryRequest(
                Sort: [new SortSpec("name")],
                Limit: options.AppScanPageSize,
                Cursor: cursor,
                IncludeTotal: false);

            var pageOutcome = await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken)
                .ConfigureAwait(false);
            if (pageOutcome is not QueryResponse page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                if (TryReadSnapshot(page.Items[i]) is { } snapshot
                    && await gate.CheckAppAsync(snapshot.Key, cancellationToken).ConfigureAwait(false) == AppServing.Allowed)
                {
                    results.Add(snapshot);
                }
            }

            if (string.IsNullOrEmpty(page.NextCursor) || page.Items.Count < options.AppScanPageSize)
            {
                break;
            }

            cursor = page.NextCursor;
        }

        return results;
    }

    public async ValueTask<AppReleaseLookupResult> GetCurrentAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (await gate.CheckAppAsync(key, cancellationToken).ConfigureAwait(false) != AppServing.Allowed)
        {
            return HostingError.Missing();
        }

        return await releaseCache.GetCurrentAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public IDisposable Subscribe(Action<AppReleaseChanged> listener) =>
        releaseCache.Subscribe(listener);

    public ValueTask<string?> ResolveQueueEngineKeyAsync(AppKey key, AppQueueBinding queue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<string?>(null);
    }

    public static BackgroundAppSnapshot? TryReadSnapshot(StoredDocument document)
    {
        if (!document.Data.TryGetValue("project_id", out var projectEl) || projectEl.ValueKind != JsonValueKind.String
            || !document.Data.TryGetValue("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
            || !document.Data.TryGetValue("releases", out var releasesEl) || releasesEl.ValueKind != JsonValueKind.Array
            || releasesEl.GetArrayLength() == 0)
        {
            return null;
        }

        var projectId = projectEl.GetString()!;
        var appName = nameEl.GetString()!;
        if (!Identifiers.IsValidDocumentId(projectId) || !AppOrigins.IsValidName(appName))
        {
            return null;
        }

        var active = releasesEl[0];
        if (active.ValueKind != JsonValueKind.Object
            || !active.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String
            || !active.TryGetProperty("manifest", out var manifestEl) || manifestEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var version = versionEl.GetString()!;
        if (!AppOrigins.IsValidVersion(version))
        {
            return null;
        }

        var parsed = AppManifestReader.Read(manifestEl, PermissiveLimits);
        return parsed switch
        {
            AppManifest manifest => new BackgroundAppSnapshot(new AppKey(projectId, appName), version, manifest, document.UpdatedAt),
            HostingError => null,
        };
    }

    public static string? ResolveDatabaseName(AppManifest manifest, string bindingName) =>
        manifest.Databases.TryGetValue(bindingName, out var binding) && !binding.Tenant
            ? binding.Name
            : null;
}

internal sealed class BackgroundClusterAdapter(
    DocumentEngine engine,
    ServerConfig config,
    SystemStore systemStore,
    TimeProvider time,
    BackgroundOptions options,
    PeerDiscovery? discovery = null) : IBackgroundCluster
{
    private readonly record struct RegionEntry(IReadOnlyList<string> Regions, DateTimeOffset ExpiresAt);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, RegionEntry> _cache = new(StringComparer.Ordinal);

    public string SelfNode => engine.NodeId;

    public string SelfRegion => DatabaseRegions.NormalizeRegion(config.Region) ?? "local";

    public IReadOnlyList<BackgroundPeerNode> GetPeers(TimeSpan silenceThreshold)
    {
        if (discovery is null)
        {
            return [];
        }

        var peers = discovery.GetPeers();
        if (peers.Count == 0)
        {
            return [];
        }

        var list = new BackgroundPeerNode[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            list[i] = new BackgroundPeerNode(
                peer.Node,
                peer.Region,
                discovery.IsReachable(peer.Node),
                discovery.IsSilentFor(peer.Node, silenceThreshold));
        }

        return list;
    }

    public async ValueTask<IReadOnlyList<string>> GetAppRegionsAsync(BackgroundAppSnapshot app, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_cache.TryGetValue(app.Key.Id, out var cached) && now < cached.ExpiresAt)
            {
                return cached.Regions;
            }
        }

        var dbName = PickPrimaryDatabaseName(app.Manifest);
        if (string.IsNullOrEmpty(dbName))
        {
            return [];
        }

        var regions = await systemStore.GetDatabaseByNameAsync(app.Key.ProjectId, dbName, cancellationToken).ConfigureAwait(false) switch
        {
            DatabaseInfo info => info.Regions,
            SystemNotFound or SystemStorageError => [],
        };

        lock (_gate)
        {
            _cache[app.Key.Id] = new RegionEntry(regions, now + options.RegionCacheLifetime);
        }

        return regions;
    }

    public void InvalidateRegions(AppKey key)
    {
        lock (_gate)
        {
            _cache.Remove(key.Id);
        }
    }

    private static string? PickPrimaryDatabaseName(AppManifest manifest)
    {
        if (manifest.Queues.Count > 0)
        {
            var dbBinding = manifest.Queues[0].Database;
            if (BackgroundAppSource.ResolveDatabaseName(manifest, dbBinding) is { } queueDb)
            {
                return queueDb;
            }
        }

        if (manifest.Databases.TryGetValue("main", out var main) && !main.Tenant && !string.IsNullOrEmpty(main.Name))
        {
            return main.Name;
        }

        foreach (var binding in manifest.Databases.Values)
        {
            if (!binding.Tenant && !string.IsNullOrEmpty(binding.Name))
            {
                return binding.Name;
            }
        }

        return null;
    }
}

internal sealed class BackgroundQueueAdapter(
    AppQueueStore queueStore,
    SystemStore systemStore,
    TimeProvider time,
    BackgroundOptions options) : IBackgroundQueueSource
{
    public ValueTask<AppQueueReceiveOutcome> ReceiveAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        int maxMessages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        queueStore.ReceiveAsync(
            CreateInvocation(app, target),
            target.DatabaseBinding,
            target.QueueName,
            maxMessages,
            leaseDuration,
            tenant: null,
            bytesIn: 0,
            cancellationToken);

    public ValueTask<AppQueueAckOutcome> AckAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        CancellationToken cancellationToken) =>
        queueStore.AckAsync(
            CreateInvocation(app, target),
            target.DatabaseBinding,
            target.QueueName,
            message.Id,
            message.Lease,
            message.Tenant,
            bytesIn: 0,
            cancellationToken);

    public ValueTask<AppQueueRetryOutcome> RetryAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        TimeSpan? delay,
        string? error,
        CancellationToken cancellationToken) =>
        queueStore.RetryAsync(
            CreateInvocation(app, target),
            target.DatabaseBinding,
            target.QueueName,
            message.Id,
            message.Lease,
            delay,
            error,
            message.Tenant,
            bytesIn: 0,
            cancellationToken);

    public ValueTask<AppQueueDeadLetterOutcome> DeadLetterAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        string? reason,
        CancellationToken cancellationToken) =>
        queueStore.DeadLetterAsync(
            CreateInvocation(app, target),
            target.DatabaseBinding,
            target.QueueName,
            message.Id,
            message.Lease,
            reason,
            message.Tenant,
            bytesIn: 0,
            cancellationToken);

    public ValueTask<AppQueueExtendOutcome> ExtendLeaseAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        queueStore.ExtendLeaseAsync(
            CreateInvocation(app, target),
            target.DatabaseBinding,
            target.QueueName,
            message.Id,
            message.Lease,
            leaseDuration,
            message.Tenant,
            bytesIn: 0,
            cancellationToken);

    public async ValueTask<AppTenant?> ResolveTenantAsync(AppKey key, string tenantId, CancellationToken cancellationToken) =>
        await systemStore.GetTenantAsync(key.ProjectId, tenantId, cancellationToken).ConfigureAwait(false) switch
        {
            TenantInfo info => new AppTenant(info.Id, info.ExternalId, AppTenants.NormalizeSlug(info.ExternalId)),
            SystemNotFound or SystemStorageError => null,
        };

    private AppInvocation CreateInvocation(BackgroundAppSnapshot app, BackgroundQueueTarget target)
    {
        var timeoutMs = app.Manifest.Limits.TimeoutMs > 0
            ? app.Manifest.Limits.TimeoutMs
            : (int)options.DefaultInvocationTimeout.TotalMilliseconds;
        var deadline = time.GetUtcNow() + TimeSpan.FromMilliseconds(timeoutMs);
        var manifest = app.Manifest;
        if (manifest.Databases.TryGetValue(target.DatabaseBinding, out var binding)
            && !binding.Tenant && binding.Access == AppAccess.Write && binding.Scope == AppDataScope.Tenant
            && manifest.Queues.Any(q => q.Name == target.QueueName && q.Database == target.DatabaseBinding))
        {
            manifest = manifest with
            {
                Tenancy = null,
                Databases = new Dictionary<string, AppDatabaseBinding>(StringComparer.Ordinal)
                {
                    [target.DatabaseBinding] = binding with { Scope = AppDataScope.Unscoped },
                },
            };
        }

        return new AppInvocation(app.Key, app.Version, manifest, AppTrigger.Queue, user: null, tenant: null, deadline);
    }
}

internal sealed class BackgroundTenancyAdapter(
    AppTenancyGate tenancyGate,
    SystemStore systemStore) : IBackgroundTenancy
{
    private const int TenantPageSize = 500;

    private static readonly AppManifest EmptyManifest = new(
        Abi: AppPlatformLimits.Abi,
        Name: "bg",
        Wire: AbiFormat.Json,
        Instances: AppInstances.Fresh,
        Limits: new AppManifestLimits(),
        Databases: new Dictionary<string, AppDatabaseBinding>(StringComparer.Ordinal),
        Buckets: new Dictionary<string, AppBucketBinding>(StringComparer.Ordinal),
        Routes: [],
        Assets: null,
        Uploads: [],
        FetchAllow: [],
        SocketOrigins: [],
        Crons: [],
        Queues: []);

    public async ValueTask<IReadOnlyList<AppTenant>> ListActiveTenantsWithFeatureAsync(
        AppKey key,
        AppTenancyBinding tenancy,
        CancellationToken cancellationToken)
    {
        var results = new List<AppTenant>();
        string? cursor = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            var page = await systemStore.ListTenantsAsync(
                key.ProjectId,
                search: null,
                type: null,
                limit: TenantPageSize,
                cursor: cursor,
                platformOwnerUserId: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (page is not TenantListResponse slice)
            {
                break;
            }

            for (var i = 0; i < slice.Items.Count; i++)
            {
                var info = slice.Items[i];
                var tenant = new AppTenant(info.Id, info.ExternalId, AppTenants.NormalizeSlug(info.ExternalId));
                if (await IsAllowedAsync(key, tenancy, tenant, cancellationToken).ConfigureAwait(false))
                {
                    results.Add(tenant);
                }
            }

            if (string.IsNullOrEmpty(slice.NextCursor) || slice.Items.Count < TenantPageSize)
            {
                break;
            }

            cursor = slice.NextCursor;
        }

        return results;
    }

    public async ValueTask<AppTenant?> ResolveTenantAsync(
        AppKey key,
        string tenantId,
        CancellationToken cancellationToken) =>
        await systemStore.GetTenantAsync(key.ProjectId, tenantId, cancellationToken).ConfigureAwait(false) switch
        {
            TenantInfo info => new AppTenant(info.Id, info.ExternalId, AppTenants.NormalizeSlug(info.ExternalId)),
            SystemNotFound or SystemStorageError => null,
        };

    public async ValueTask<bool> IsAllowedAsync(
        AppKey key,
        AppTenancyBinding tenancy,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        var manifest = EmptyManifest with { Tenancy = tenancy };
        return await tenancyGate.CheckAsync(key, manifest, tenant, cancellationToken).ConfigureAwait(false) switch
        {
            AppTenancyAllowed => true,
            AppTenantRequired or AppFeatureOff => false,
        };
    }
}

internal sealed class BackgroundReleaseResolverAdapter(IAppReleaseSelector selector) : IBackgroundReleaseResolver
{
    public ValueTask<AppReleaseLookupResult> ResolveAsync(
        AppKey key,
        AppTenant? tenant,
        CancellationToken cancellationToken) =>
        selector.SelectAsync(key, previewVersion: null, visitor: tenant?.Id ?? string.Empty, tenant, cancellationToken);
}

internal sealed class BackgroundInvokerAdapter(
    IAppEdgeInvoker edgeInvoker,
    AppLogStream logStream,
    IAppReleaseSelector? releaseSelector = null,
    AppReleaseCache? releaseCache = null,
    AppExecutor? executor = null,
    TimeProvider? time = null,
    AppTraceRecorder? traceRecorder = null,
    Observe.Errors.ErrorSink? errorSink = null,
    IEnumerable<IAppCallObserver>? observers = null) : IBackgroundInvoker
{
    private readonly IAppCallObserver[] _observers = observers?.ToArray() ?? [];

    public async ValueTask<AppCallResult> InvokeCurrentAsync(
        AppKey key,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        CancellationToken cancellationToken,
        string? traceparent = null)
    {
        var hasPropagatedTrace = !string.IsNullOrEmpty(traceparent) && traceRecorder is not null;
        if (executor is not null && (hasPropagatedTrace || releaseSelector is not null))
        {
            AppReleaseLookupResult? selected = null;
            if (releaseSelector is not null)
            {
                selected = await releaseSelector.SelectAsync(key, previewVersion: null, visitor: tenant?.Id ?? string.Empty, tenant, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (releaseCache is not null)
            {
                selected = await releaseCache.GetCurrentAsync(key, cancellationToken).ConfigureAwait(false);
            }

            if (selected is AppReleaseLookupEntry entry)
            {
                var activeVersion = releaseCache is not null && releaseCache.TryGetCached(key, out var cached) && cached is not null
                    ? cached.Release.Version
                    : null;
                var versionDiffers = !string.Equals(entry.Release.Version, activeVersion, StringComparison.Ordinal);
                if ((hasPropagatedTrace || versionDiffers)
                    && !entry.Release.NeedsRedeploy
                    && !string.IsNullOrEmpty(entry.Release.ModuleSha256)
                    && entry.Release.Manifest is { ValueKind: JsonValueKind.Object } manifestEl
                    && AppManifestReader.Read(manifestEl, BackgroundAppSource.PermissiveLimits) is AppManifest manifest)
                {
                    var clock = time ?? TimeProvider.System;
                    var timeoutMs = manifest.Limits.TimeoutMs > 0 ? manifest.Limits.TimeoutMs : 30_000;
                    var now = clock.GetUtcNow();
                    var traceSession = traceRecorder?.BeginBackgroundInvocation(key, traceparent);
                    var resolvedTraceId = traceSession?.TraceId
                        ?? BackgroundResultChecks.ExtractTraceId(traceparent)
                        ?? Edge.AppEdgeHeaders.ResolveTraceId(null);
                    var trace = traceSession?.Trace ?? new AppTrace(resolvedTraceId);
                    var invocation = new AppInvocation(key, entry.Release.Version, manifest, trigger, user, tenant, now + TimeSpan.FromMilliseconds(timeoutMs))
                    {
                        Trace = trace,
                    };
                    var source = new AppModuleSource(key, entry.Release.Version, entry.Release.ModuleSha256, manifest);
                    var started = clock.GetTimestamp();
                    var processor = TimeSpan.Zero;
                    var result = await executor.InvokeAsync(invocation, source, call, elapsed => processor = elapsed, cancellationToken).ConfigureAwait(false);
                    var duration = clock.GetElapsedTime(started);
                    CompleteDirectCall(key, entry.Release.Version, trigger, call, duration, processor, result, traceSession, tenant?.Id);
                    if (result is HostingError err
                        && err.Status >= StatusCodes.Status500InternalServerError
                        && (manifest.Observability?.Errors ?? true)
                        && errorSink is not null)
                    {
                        var faultText = Edge.AppEdgeInvoker.TryReadFaultText(logStream, key, invocation.Id);
                        var msg = !string.IsNullOrWhiteSpace(faultText)
                            && string.Equals(err.Message, "The application failed.", StringComparison.Ordinal)
                            ? Edge.AppEdgeInvoker.FirstLineOf(faultText)
                            : err.Message;
                        errorSink.Capture(new Observe.Errors.ErrorCapture(
                            Key: key,
                            Version: entry.Release.Version,
                            Trigger: trigger,
                            Type: string.IsNullOrEmpty(err.Code) ? $"http_{err.Status}" : err.Code,
                            Message: msg,
                            Stack: faultText,
                            Source: Observe.Errors.ErrorSource.Auto,
                            Level: Observe.Errors.ErrorLevel.Error,
                            Method: trigger.ToString().ToUpperInvariant(),
                            RoutePath: "/" + call.Export,
                            Status: err.Status,
                            ErrorCode: err.Code,
                            TenantId: tenant?.Id,
                            UserId: user?.Id,
                            TraceId: resolvedTraceId,
                            InvocationId: invocation.Id,
                            Trace: trace,
                            ErrorsEnabled: true));
                    }

                    return result;
                }
            }
        }

        return await edgeInvoker.InvokeCurrentAsync(key, trigger, user, tenant, call, cancellationToken).ConfigureAwait(false);
    }

    private void CompleteDirectCall(
        AppKey key,
        string version,
        AppTrigger trigger,
        AppCall call,
        TimeSpan duration,
        TimeSpan processor,
        AppCallResult result,
        AppTraceSession? traceSession,
        string? tenantId)
    {
        var method = trigger.ToString().ToUpperInvariant();
        var path = "/" + call.Export;
        var (status, errorCode) = result switch
        {
            AppCallOutput output => BackgroundResultChecks.TryExtractFailure(output, out var code, out _)
                ? (500, (string?)code)
                : (200, (string?)null),
            HostingError error => (error.Status, (string?)error.Code),
        };
        var durationMs = (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue);
        logStream.RecordCall(key, method, path, status, durationMs, trigger, version, errorCode, tenantId);
        var responseBytes = result switch
        {
            AppCallOutput output => output.Body.Length,
            HostingError => 0,
        };
        var measure = new AppCallMeasure(key, version, trigger, status, duration, processor, call.Body.Length, responseBytes, errorCode);
        foreach (var observer in _observers)
        {
            try
            {
                observer.Observe(measure);
            }
            catch (Exception)
            {
            }
        }

        if (traceRecorder is null || traceSession is null)
        {
            return;
        }

        try
        {
            traceRecorder.Complete(new AppTraceCompletion(
                traceSession,
                key,
                version,
                trigger,
                method,
                path,
                status,
                duration,
                errorCode, tenantId));
        }
        catch (Exception)
        {
        }
    }

    public void RecordMissingExport(AppKey key, AppTrigger trigger, string version, string exportName, string? tenantId)
    {
        logStream.RecordFault(key, trigger, version, BackgroundResultChecks.MissingExportCode, status: 502, durationMs: 0, method: trigger.ToString().ToUpperInvariant(), path: $"/{exportName}", tenantId: tenantId);
        logStream.RecordGuestLine(
            key,
            AppLogLevel.Error,
            $"Background export '{exportName}' was not found in release {version}.",
            fields: new Dictionary<string, string>(StringComparer.Ordinal) { ["export"] = exportName, ["trigger"] = trigger.ToString() },
            invocationId: string.Empty,
            version: version, tenantId: tenantId);
    }

    public void RecordFailure(AppKey key, AppTrigger trigger, string version, string errorCode, int durationMs, string? tenantId) =>
        logStream.RecordFault(key, trigger, version, errorCode, status: 502, durationMs: durationMs, method: trigger.ToString().ToUpperInvariant(), path: "/", tenantId: tenantId);

    public void RecordError(
        AppKey key,
        AppTrigger trigger,
        string version,
        string exportName,
        string errorCode,
        string message,
        string? stack = null,
        string? tenantId = null,
        string? traceId = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
        if (errorSink is null)
        {
            return;
        }

        var errorsEnabled = true;
        if (releaseCache is not null
            && releaseCache.TryGetCached(key, out var cached)
            && cached is not null
            && cached.Release.Manifest is { ValueKind: JsonValueKind.Object } manifestEl
            && AppManifestReader.Read(manifestEl, BackgroundAppSource.PermissiveLimits) is AppManifest manifest)
        {
            errorsEnabled = manifest.Observability?.Errors ?? true;
        }

        errorSink.Capture(new Observe.Errors.ErrorCapture(
            Key: key,
            Version: version,
            Trigger: trigger,
            Type: string.IsNullOrEmpty(errorCode) ? "app_failed" : errorCode,
            Message: message,
            Stack: stack,
            Source: Observe.Errors.ErrorSource.Auto,
            Level: Observe.Errors.ErrorLevel.Error,
            Method: trigger.ToString().ToUpperInvariant(),
            RoutePath: string.IsNullOrEmpty(exportName) ? "/" : "/" + exportName,
            Status: StatusCodes.Status502BadGateway,
            ErrorCode: errorCode,
            TenantId: tenantId,
            TraceId: string.IsNullOrWhiteSpace(traceId) ? Edge.AppEdgeHeaders.ResolveTraceId(null) : traceId,
            Tags: tags,
            ErrorsEnabled: errorsEnabled));
    }
}
