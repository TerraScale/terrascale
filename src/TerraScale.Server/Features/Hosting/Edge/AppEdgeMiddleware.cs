using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed record AppEdgeOptions(
    int RequestsPerClient = 3000,
    int RequestsPerClientAndApp = 600,
    int MinBodyBytesPerSecond = 64 * 1024,
    TimeSpan? MaxBodySilence = null,
    bool? PublicUrlIsHttps = null)
{
    internal TimeSpan BodySilence => MaxBodySilence ?? TimeSpan.FromSeconds(10);
}

internal delegate Task AppEdgeHostRouteHandler(HttpContext context, AppRouteMatch match, CancellationToken cancellationToken);

internal sealed class AppEdgeHostingFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<AppBookmarkCookie>();
        services.AddSingleton<IServerInitializer, AppMembershipSchema>();
        services.AddSingleton<AppMembershipCheck>(static sp => sp.GetRequiredService<AppTenants>().IsMemberAsync);
        var publicHost = new Uri(config.PublicUrl).Host;
        var routesFile = Environment.GetEnvironmentVariable("TS_APP_ROUTES_FILE");
        services.AddSingleton(sp => new AppEdgeRouter(
            sp.GetRequiredService<AppOrigins>(),
            publicHost,
            sp.GetRequiredService<TimeProvider>(),
            operatorRoutesFile: routesFile,
            domainStore: sp.GetService<AppDomainStore>(),
            releaseStore: sp.GetService<AppReleaseStore>(),
            tenants: sp.GetService<TerraScale.Server.Features.Hosting.Identity.AppTenants>(),
            engine: sp.GetService<TerraScale.Engine.DocumentEngine>(),
            database: sp.GetService<HostingDatabase>(),
            previewSelector: sp.GetService<Rollouts.AppReleaseSelector>()));
    }
}

internal sealed class AppEdgeMiddleware
{
    private const int ReadBufferSize = 16 * 1024;

    private readonly RequestDelegate _next;
    private readonly AppEdgeRouter _router;
    private readonly IAppEdgeInvoker _invoker;
    private readonly IAppReleaseSelector _releaseSelector;
    private readonly ReleaseWarmup? _releaseWarmup;
    private readonly TimeProvider _time;
    private readonly LocalRateLimiter? _rateLimiter;
    private readonly AppServingGate? _servingGate;
    private readonly IAppEdgeStage[] _stages;
    private readonly IAppResponseCache? _responseCache;
    private readonly ResolveAppEdgeSession? _resolveSession;
    private readonly AppTenants? _tenants;
    private readonly AppTenancyGate? _tenancyGate;
    private readonly AppEdgeHostRouteHandler? _hostRouteHandler;
    private readonly BillingStore? _billing;
    private readonly SystemStore? _system;
    private readonly MetricsAggregator? _metrics;
    private readonly DashboardAssets? _dashboardAssets;
    private readonly ILogger<AppEdgeMiddleware> _logger;
    private readonly AppEdgeOptions _options;
    private readonly bool _publicUrlIsHttps;
    private readonly string? _region;
    private readonly AppBookmarkCookie? _bookmarks;

    public AppEdgeMiddleware(
        RequestDelegate next,
        AppEdgeRouter router,
        IAppEdgeInvoker invoker,
        IAppReleaseSelector releaseSelector,
        TimeProvider time,
        ReleaseWarmup? releaseWarmup = null,
        LocalRateLimiter? rateLimiter = null,
        AppServingGate? servingGate = null,
        IEnumerable<IAppEdgeStage>? stages = null,
        IAppResponseCache? responseCache = null,
        AppIdentity? identity = null,
        ResolveAppEdgeSession? resolveSession = null,
        AppTenancyGate? tenancyGate = null,
        AppEdgeHostRouteHandler? hostRouteHandler = null,
        BillingStore? billing = null,
        SystemStore? system = null,
        MetricsAggregator? metrics = null,
        DashboardAssets? dashboardAssets = null,
        ILogger<AppEdgeMiddleware>? logger = null,
        ServerConfig? config = null,
        AppEdgeOptions? options = null,
        AppTenants? tenants = null,
        AppBookmarkCookie? bookmarks = null)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(releaseSelector);
        ArgumentNullException.ThrowIfNull(time);

        _bookmarks = bookmarks;
        _region = config?.Region;
        _next = next;
        _router = router;
        _invoker = invoker;
        _releaseSelector = releaseSelector;
        _releaseWarmup = releaseWarmup;
        _time = time;
        _rateLimiter = rateLimiter;
        _servingGate = servingGate;
        _stages = stages is null
            ? []
            : stages.Where(static stage => stage is not null).OrderBy(static stage => stage.Order).ToArray();
        _responseCache = responseCache;
        _resolveSession = resolveSession ?? (identity is null ? null : AppEdgeInvoker.CreateIdentitySessionResolver(identity));
        _tenants = tenants;
        _tenancyGate = tenancyGate;
        _hostRouteHandler = hostRouteHandler;
        _billing = billing;
        _system = system;
        _metrics = metrics;
        _dashboardAssets = dashboardAssets;
        _logger = logger ?? NullLogger<AppEdgeMiddleware>.Instance;
        _options = options ?? new AppEdgeOptions();
        _publicUrlIsHttps = _options.PublicUrlIsHttps ?? config?.PublicUrlIsHttps ?? false;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.RequestAborted;
        var rawPath = context.Request.Path.Value ?? "/";

        var route = await _router.ResolveAsync(context.Request.Host, rawPath, ct).ConfigureAwait(false);
        var resolvedRoute = route switch
        {
            AppRouteMatch resolved => (Match: (AppRouteMatch?)resolved, Platform: false, Error: (HostingError?)null),
            AppRoutePlatform => (null, true, null),
            AppRouteNotFound => (null, false, HostingError.Missing()),
            AppRouteTenantNotFound => (null, false, HostingError.Missing()),
            AppRouteUnavailable => (null, false, HostingError.Storage()),
        };
        if (resolvedRoute.Platform)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (resolvedRoute.Match is not { } match)
        {
            await AppEdgeResponse.WriteErrorAsync(context, resolvedRoute.Error!, _publicUrlIsHttps, ct).ConfigureAwait(false);
            return;
        }

        if (_dashboardAssets is not null && AppWeb.IsAsset(context.Request, _dashboardAssets))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        AppEdgeHeaders.EnsureRequestId(context);

        var isPreview = match.PreviewVersion is not null;
        if (isPreview)
        {
            AppEdgeHeaders.MarkPreviewRequest(context);
        }

        if (match.Mount.Length != 0)
        {
            context.Request.PathBase = new PathString(match.Mount);
            context.Request.Path = new PathString(match.Path);
        }

        if (!TryAcquireRateLimit(context, match, out var exceeded))
        {
            context.Response.Headers.RetryAfter = Math.Max(1L, (long)Math.Ceiling(exceeded.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await AppEdgeResponse.WriteErrorAsync(
                context,
                new HostingError(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests."),
                _publicUrlIsHttps,
                ct).ConfigureAwait(false);
            return;
        }

        using var suspensionWatch = _servingGate?.Watch(match.Key, context);
        if (_servingGate is not null)
        {
            var serving = await _servingGate.CheckAppAsync(match.Key, ct).ConfigureAwait(false);
            if (serving != AppServing.Allowed)
            {
                await AppServingGate.RejectAsync(context, serving).ConfigureAwait(false);
                return;
            }
        }

        if (_bookmarks is not null && context.Request.Headers.Cookie.Count > 0)
        {
            await _bookmarks.ReadAsync(context, match, ct).ConfigureAwait(false);
        }

        if (match.IsHostOwned || AppEdgeHeaders.IsHostOwnedPath(match.Path))
        {
            if (isPreview)
            {
                await AppEdgeResponse.WriteErrorAsync(context, HostingError.Missing(), _publicUrlIsHttps, ct).ConfigureAwait(false);
                return;
            }

            if (_hostRouteHandler is not null)
            {
                _bookmarks?.TrackHostRoute(context, match);
                await _hostRouteHandler(context, match, ct).ConfigureAwait(false);
            }
            else
            {
                await AppEdgeResponse.WriteErrorAsync(context, HostingError.Missing(), _publicUrlIsHttps, ct).ConfigureAwait(false);
            }

            return;
        }

        var quotaResult = await CheckMonthlyQuotaAsync(context, match.Key.ProjectId, ct).ConfigureAwait(false);
        var quotaDecision = quotaResult switch
        {
            QuotaProceed proceed => (Proceed: (QuotaProceed?)proceed, Error: (HostingError?)null),
            QuotaBlocked blocked => (null, blocked.Error),
        };
        if (quotaDecision.Proceed is not { } allowedQuota)
        {
            await AppEdgeResponse.WriteErrorAsync(context, quotaDecision.Error!, _publicUrlIsHttps, ct).ConfigureAwait(false);
            return;
        }

        var projectOwnerId = allowedQuota.OwnerId;
        var reservedAllowance = allowedQuota.Allowance;

        var started = _time.GetTimestamp();
        long bytesIn = 0;
        var completed = false;
        AppEdgeCompressionFeature? compression = null;

        try
        {
            AppCaller? user = null;
            if (!isPreview && _resolveSession is not null)
            {
                var token = AppEdgeHeaders.ReadSessionToken(context.Request);
                if (token.Length > 0)
                {
                    var sessionOutcome = await _resolveSession(match.AuthKey, match.Key, token, ct).ConfigureAwait(false);
                    switch (sessionOutcome)
                    {
                        case AppCaller caller:
                            user = caller;
                            break;
                        case AppEdgeSessionAnonymous:
                            break;
                        case HostingError error:
                            await AppEdgeResponse.WriteErrorAsync(context, error, _publicUrlIsHttps, ct).ConfigureAwait(false);
                            completed = true;
                            return;
                    }
                }
            }

            var previewVersion = match.PreviewVersion;
            var visitor = user is not null
                ? "user:" + user.Id
                : "ip:" + LocalRateLimiter.ClientKey(context.Connection.RemoteIpAddress);
            var releaseLookup = await _releaseSelector.SelectAsync(match.Key, previewVersion, visitor, match.Tenant, ct).ConfigureAwait(false);
            var releaseResolved = releaseLookup switch
            {
                AppReleaseLookupEntry found => (Entry: (AppReleaseLookupEntry?)found, Error: (HostingError?)null),
                HostingError error => (null, error),
            };
            if (releaseResolved.Entry is not { } releaseEntry)
            {
                await AppEdgeResponse.WriteErrorAsync(context, releaseResolved.Error!, _publicUrlIsHttps, ct).ConfigureAwait(false);
                completed = true;
                return;
            }

            if (_releaseWarmup is not null)
            {
                releaseEntry = _releaseWarmup.SelectForServing(releaseEntry, previewVersion);
            }

            var manifestResult = AppEdgeManifestCache.GetOrParse(releaseEntry.Release);
            var manifestResolved = manifestResult switch
            {
                AppManifest parsed => (Manifest: (AppManifest?)parsed, Error: (HostingError?)null),
                HostingError error => (null, error),
            };
            if (manifestResolved.Manifest is not { } manifest)
            {
                await AppEdgeResponse.WriteErrorAsync(context, manifestResolved.Error!, _publicUrlIsHttps, ct).ConfigureAwait(false);
                completed = true;
                return;
            }

            if (user is not null && manifest.Tenancy is { Required: true }
                && (match.Tenant is null || _tenants is null
                    || !await _tenants.IsMemberAsync(match.AuthKey, user.Id, match.Tenant.Id, ct)))
            {
                user = null;
            }

            if (isPreview && releaseEntry.Key.Preview is null)
            {
                await AppEdgeResponse.WriteErrorAsync(context, HostingError.Missing(), _publicUrlIsHttps, ct);
                return;
            }
            var edgeRequest = new AppEdgeRequest(
                context,
                isPreview ? releaseEntry.Key : match.Key,
                match.Host,
                match.Mount,
                match.Path,
                releaseEntry,
                manifest,
                user,
                match.Tenant);

            context.Response.OnStarting(static state =>
            {
                var (http, route, isHttps, authenticated, cookies, region) = ((HttpContext, AppRouteMatch, bool, bool, AppBookmarkCookie?, string?))state;
                if (http.Features.Get<AppBookmarks>() is { } bookmarks)
                {
                    cookies?.Write(http, route, bookmarks);
                }

                AppEdgeHeaders.ApplyFinalSecurityHeaders(http, isHttps, authenticated, route.PreviewVersion is not null);
                if (region is { Length: > 0 })
                {
                    http.Response.Headers[AppEdgeHeaders.RegionHeader] = region;
                }

                return Task.CompletedTask;
            }, (context, match, _publicUrlIsHttps, user is not null, _bookmarks, _region));

            var browserTelemetryEnabled = manifest.Observability is { Browser: true } or { Analytics: true };
            if (!isPreview && browserTelemetryEnabled && AppEdgeHeaders.IsObservabilityPath(match.Path))
            {
                for (var i = 0; i < _stages.Length; i++)
                {
                    var stage = _stages[i];
                    if (stage.Order >= 5 && !string.Equals(stage.GetType().Name, "AppObserveBrowserStage", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (await stage.TryHandleAsync(edgeRequest, ct).ConfigureAwait(false))
                    {
                        bytesIn = context.Request.ContentLength ?? 0;
                        completed = true;
                        return;
                    }
                }
            }

            var tenancyOutcome = await AppEdgeTenancy.CheckAsync(_tenancyGate, match.Key, manifest, match.Tenant, ct).ConfigureAwait(false);
            switch (tenancyOutcome)
            {
                case AppTenancyAllowed:
                    break;
                case AppTenantRequired:
                case AppFeatureOff:
                    await AppEdgeResponse.WriteErrorAsync(context, HostingError.Missing(), _publicUrlIsHttps, ct).ConfigureAwait(false);
                    completed = true;
                    return;
            }

            compression = AppEdgeResponse.TryAttachCompression(context);

            for (var i = 0; i < _stages.Length; i++)
            {
                if (_stages[i].Order < 5 || (isPreview && _stages[i] is not (Rollouts.AppPreviewEdgeStage or Assets.AppAssetStage or SharedAssets.SharedAssetStage or Uploads.AppEdgeUploads or Sockets.AppSocketsStage)))
                {
                    continue;
                }

                if (await _stages[i].TryHandleAsync(edgeRequest, ct).ConfigureAwait(false))
                {
                    bytesIn = context.Request.ContentLength ?? 0;
                    completed = true;
                    return;
                }
            }

            var cacheableMethod = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            if (!isPreview && cacheableMethod && _responseCache is not null
                && context.Features.Get<AppBookmarks>() is null
                && await _responseCache.TryServeAsync(edgeRequest, ct).ConfigureAwait(false))
            {
                completed = true;
                return;
            }

            var bodyOutcome = await ReadRequestBodyAsync(context, ct).ConfigureAwait(false);
            var bodyResolved = bodyOutcome switch
            {
                BodyBytes ready => (Body: (ReadOnlyMemory<byte>?)ready.Bytes, Error: (HostingError?)null),
                BodyRejected rejected => (null, rejected.Error),
            };
            if (bodyResolved.Body is not { } requestBody)
            {
                await AppEdgeResponse.WriteErrorAsync(context, bodyResolved.Error!, _publicUrlIsHttps, ct).ConfigureAwait(false);
                completed = true;
                return;
            }

            bytesIn = requestBody.Length;

            var meta = _invoker.Describe(edgeRequest);
            var call = new AppCall("handle", meta, requestBody);
            var result = await _invoker.InvokeAsync(edgeRequest, AppTrigger.Http, call, ct).ConfigureAwait(false);

            if (isPreview && result is AppCallOutput previewOutput && AppEdgeResponse.HasDirective(previewOutput.Meta, out _, out var kind)
                && kind is not ("proxy" or "live"))
            {
                await AppEdgeResponse.WriteErrorAsync(context, HostingError.Missing(), _publicUrlIsHttps, ct);
                return;
            }
            if (!isPreview
                && cacheableMethod
                && _responseCache is not null
                && context.Features.Get<AppBookmarks>() is null
                && result is AppCallOutput output
                && !AppEdgeResponse.HasDirective(output.Meta, out _, out _))
            {
                _responseCache.Store(edgeRequest, output);
            }

            await _invoker.RespondAsync(edgeRequest, result, ct).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (compression is not null)
            {
                try
                {
                    if (completed)
                    {
                        await compression.FinishAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    context.Features.Set(compression.Original);
                    await compression.DisposeAsync().ConfigureAwait(false);
                }
            }

            RecordMetering(context, match, started, bytesIn, completed, projectOwnerId, reservedAllowance);
        }
    }

    private bool TryAcquireRateLimit(HttpContext context, AppRouteMatch match, out RateLimitExceeded exceeded)
    {
        exceeded = default;
        if (_rateLimiter is null)
        {
            return true;
        }

        var client = LocalRateLimiter.ClientKey(context.Connection.RemoteIpAddress);
        var authPost = match.Path.StartsWith("/_auth", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(context.Request.Method)
            && !string.Equals(match.Path, "/_auth/token", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(match.Path, "/_auth/revoke", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(match.Path, "/_auth/introspect", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(match.Path, "/_auth/userinfo", StringComparison.OrdinalIgnoreCase);

        RateLimitDecision decision;
        if (authPost)
        {
            decision = _rateLimiter.Acquire("app-auth:" + client, _rateLimiter.Limit);
        }
        else
        {
            decision = _rateLimiter.Acquire("apps:" + client, _options.RequestsPerClient) switch
            {
                RateLimitAllowed => _rateLimiter.Acquire($"app:{match.Key.Id}:{client}", _options.RequestsPerClientAndApp),
                RateLimitExceeded outerLimited => outerLimited,
            };
        }

        var deniedRate = decision switch
        {
            RateLimitAllowed => (RateLimitExceeded?)null,
            RateLimitExceeded limited => limited,
        };
        if (deniedRate is { } limitedHit)
        {
            exceeded = limitedHit;
            return false;
        }

        return true;
    }

    private async ValueTask<QuotaStep> CheckMonthlyQuotaAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (_billing is null || _system is null || PlatformIdentity.IsPlatformProject(projectId))
        {
            return new QuotaProceed(null, null);
        }

        ProjectInfo project;
        if (_system.TryGetCachedProject(projectId, out var cachedProject))
        {
            project = cachedProject;
        }
        else
        {
            var lookup = await _system.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
            var resolvedProject = lookup switch
            {
                ProjectInfo found => (Project: (ProjectInfo?)found, Error: (HostingError?)null),
                SystemNotFound => (null, HostingError.Missing()),
                SystemStorageError => (null, HostingError.Storage()),
            };
            if (resolvedProject.Project is not { } loadedProject)
            {
                return new QuotaBlocked(resolvedProject.Error!);
            }

            project = loadedProject;
        }

        if (!_billing.TryGetCachedMonthlyRequestQuota(project.OwnerId, project.Id, out var quota))
        {
            quota = await _billing.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, cancellationToken).ConfigureAwait(false);
        }

        var denial = PlanQuotaHttp.QuotaDenial(_billing.MarkAssignedPlan(project.OwnerId, project.Id, quota), project.Id, _logger);
        if (denial is { } denied)
        {
            return new QuotaBlocked(new HostingError(denied.StatusCode, denied.Error.Code, denied.Error.Message));
        }

        OperationAllowance? reserved = null;
        if (quota is QuotaAvailable { Operations: { } allowance })
        {
            if (allowance.TryReserve(1))
            {
                reserved = allowance;
            }
            else
            {
                var slow = await OperationAllowance.ReserveSingleAsync(context, project.Id, quota).ConfigureAwait(false);
                var slowDenial = PlanQuotaHttp.QuotaDenial(_billing.MarkAssignedPlan(project.OwnerId, project.Id, slow), project.Id, _logger);
                if (slowDenial is { } slowDenied)
                {
                    return new QuotaBlocked(new HostingError(slowDenied.StatusCode, slowDenied.Error.Code, slowDenied.Error.Message));
                }

                reserved = allowance;
            }
        }

        return new QuotaProceed(project.OwnerId, reserved);
    }

    private async ValueTask<BodyReadOutcome> ReadRequestBodyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (HttpMethods.IsHead(request.Method))
        {
            return new BodyBytes(ReadOnlyMemory<byte>.Empty);
        }

        var declared = request.ContentLength;
        if (declared is > AppPlatformLimits.MaxRequestBytes)
        {
            await RefusedBody.DiscardAsync(context, declared.Value, _time).ConfigureAwait(false);
            return new BodyRejected(new HostingError(
                StatusCodes.Status413PayloadTooLarge,
                "payload_too_large",
                "The request body exceeds the 8 MiB limit."));
        }

        if (declared == 0)
        {
            return new BodyBytes(ReadOnlyMemory<byte>.Empty);
        }

        if (declared is null && request.Headers.TransferEncoding.Count == 0 && !MayHaveBody(request.Method))
        {
            return new BodyBytes(ReadOnlyMemory<byte>.Empty);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = AppPlatformLimits.MaxRequestBytes;
        }

        var capacity = declared is > 0 ? (int)Math.Min(declared.Value, 64 * 1024) : 4096;
        using var buffer = new MemoryStream(capacity);
        var chunk = new byte[ReadBufferSize];
        var maxSilence = _options.BodySilence;
        var patience = maxSilence;
        var minRate = Math.Max(1, _options.MinBodyBytesPerSecond);
        long total = 0;

        while (true)
        {
            if (patience <= TimeSpan.Zero)
            {
                return new BodyRejected(new HostingError(
                    StatusCodes.Status408RequestTimeout,
                    "request_timeout",
                    "The request body was not received in time."));
            }

            using var readLimit = new CancellationTokenSource(patience, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readLimit.Token);
            var readStarted = _time.GetTimestamp();

            int count;
            try
            {
                count = await request.Body.ReadAsync(chunk, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (readLimit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new BodyRejected(new HostingError(
                    StatusCodes.Status408RequestTimeout,
                    "request_timeout",
                    "The request body was not received in time."));
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return new BodyRejected(new HostingError(
                    StatusCodes.Status413PayloadTooLarge,
                    "payload_too_large",
                    "The request body exceeds the 8 MiB limit."));
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status408RequestTimeout)
            {
                return new BodyRejected(new HostingError(
                    StatusCodes.Status408RequestTimeout,
                    "request_timeout",
                    "The request body was not received in time."));
            }
            catch (BadHttpRequestException)
            {
                return new BodyRejected(HostingError.Invalid("The request body could not be read."));
            }

            if (count == 0)
            {
                break;
            }

            total += count;
            if (total > AppPlatformLimits.MaxRequestBytes)
            {
                return new BodyRejected(new HostingError(
                    StatusCodes.Status413PayloadTooLarge,
                    "payload_too_large",
                    "The request body exceeds the 8 MiB limit."));
            }

            buffer.Write(chunk, 0, count);

            var elapsed = _time.GetElapsedTime(readStarted);
            var credit = TimeSpan.FromSeconds((double)count / minRate);
            var nextPatience = patience - elapsed + credit;
            patience = nextPatience < TimeSpan.Zero
                ? TimeSpan.Zero
                : nextPatience > maxSilence ? maxSilence : nextPatience;
        }

        return new BodyBytes(total == 0 ? ReadOnlyMemory<byte>.Empty : buffer.ToArray());
    }

    private void RecordMetering(
        HttpContext context,
        AppRouteMatch match,
        long started,
        long bytesIn,
        bool completed,
        string? projectOwnerId,
        OperationAllowance? reservedAllowance)
    {
        var status = completed
            ? context.Response.StatusCode
            : context.RequestAborted.IsCancellationRequested
                ? StatusCodes.Status499ClientClosedRequest
                : StatusCodes.Status500InternalServerError;

        var serverOrAbort = status >= StatusCodes.Status500InternalServerError
            || status == StatusCodes.Status499ClientClosedRequest;
        if (serverOrAbort)
        {
            reservedAllowance?.Release(1);
        }

        if (_metrics is null
            || status is StatusCodes.Status401Unauthorized or StatusCodes.Status402PaymentRequired or StatusCodes.Status403Forbidden)
        {
            return;
        }

        var latencyUs = (long)_time.GetElapsedTime(started).TotalMicroseconds;
        var bytesOut = context.Response.ContentLength ?? 0;
        _metrics.Record(
            match.Key.ProjectId,
            database: null,
            EndpointGroups.Functions,
            $"app:{match.Key.Name}",
            _metrics.Region,
            status,
            latencyUs,
            bytesIn,
            bytesOut,
            operations: serverOrAbort ? 0 : 1,
            ownerId: projectOwnerId);
    }

    private static bool MayHaveBody(string method) =>
        HttpMethods.IsPost(method)
        || HttpMethods.IsPut(method)
        || HttpMethods.IsPatch(method)
        || HttpMethods.IsDelete(method);

    private readonly record struct QuotaProceed(string? OwnerId, OperationAllowance? Allowance);
    private readonly record struct QuotaBlocked(HostingError Error);
    private readonly union QuotaStep(QuotaProceed, QuotaBlocked);

    private readonly record struct BodyBytes(ReadOnlyMemory<byte> Bytes);
    private readonly record struct BodyRejected(HostingError Error);
    private readonly union BodyReadOutcome(BodyBytes, BodyRejected);
}
