using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Hosting.SharedAssets;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed partial class AppEdgeInvoker : IAppEdgeInvoker
{
    private static readonly JsonSerializerOptions DescribeJsonOptions = new(HostingJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly AppExecutor _executor;
    private readonly AppReleaseCache _releaseCache;
    private readonly AppLogStream _logs;
    private readonly AppEdgeRouter _router;
    private readonly IAppReleaseSelector? _releaseSelector;
    private readonly ReleaseWarmup? _releaseWarmup;
    private readonly AppServingGate? _servingGate;
    private readonly AppTenants? _tenants;
    private readonly AppTenancyGate? _tenancyGate;
    private readonly ResolveAppEdgeSession? _resolveSession;
    private readonly SharedAssetMounts? _sharedAssets;
    private readonly DescribeAppSharedAssets? _describeSharedAssets;
    private readonly ErrorSink? _hostErrorSink;
    private readonly AppTraceRecorder? _traceRecorder;
    private readonly IAppEdgeErrorSink? _errorSink;
    private readonly IAppEdgeTraceSink? _traceSink;
    private readonly FrozenDictionary<string, IAppDirective> _directives;
    private readonly IAppCallObserver[] _observers;
    private readonly TimeProvider _time;
    private readonly bool _publicUrlIsHttps;

    public AppEdgeInvoker(
        AppExecutor executor,
        AppReleaseCache releaseCache,
        AppLogStream logs,
        AppEdgeRouter router,
        TimeProvider time,
        IAppReleaseSelector? releaseSelector = null,
        ReleaseWarmup? releaseWarmup = null,
        IEnumerable<IAppDirective>? directives = null,
        IEnumerable<IAppCallObserver>? observers = null,
        AppServingGate? servingGate = null,
        AppTenants? tenants = null,
        AppTenancyGate? tenancyGate = null,
        AppIdentity? identity = null,
        ResolveAppEdgeSession? resolveSession = null,
        SharedAssetMounts? sharedAssets = null,
        DescribeAppSharedAssets? describeSharedAssets = null,
        ErrorSink? hostErrorSink = null,
        AppTraceRecorder? traceRecorder = null,
        IAppEdgeErrorSink? errorSink = null,
        IAppEdgeTraceSink? traceSink = null,
        ServerConfig? config = null,
        AppEdgeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(releaseCache);
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(time);

        _executor = executor;
        _releaseCache = releaseCache;
        _logs = logs;
        _router = router;
        _time = time;
        _releaseSelector = releaseSelector;
        _releaseWarmup = releaseWarmup;
        _servingGate = servingGate;
        _tenants = tenants;
        _tenancyGate = tenancyGate;
        _resolveSession = resolveSession ?? (identity is null ? null : CreateIdentitySessionResolver(identity));
        _sharedAssets = sharedAssets;
        _describeSharedAssets = describeSharedAssets;
        _hostErrorSink = hostErrorSink;
        _traceRecorder = traceRecorder;
        _errorSink = errorSink;
        _traceSink = traceSink;
        _publicUrlIsHttps = options?.PublicUrlIsHttps ?? config?.PublicUrlIsHttps ?? false;

        var directiveMap = new Dictionary<string, IAppDirective>(StringComparer.Ordinal);
        if (directives is not null)
        {
            foreach (var directive in directives)
            {
                if (directive is not null && !string.IsNullOrWhiteSpace(directive.Kind))
                {
                    directiveMap[directive.Kind] = directive;
                }
            }
        }

        _directives = directiveMap.ToFrozenDictionary(StringComparer.Ordinal);
        _observers = observers is null ? [] : observers.Where(static item => item is not null).ToArray();
    }

    public JsonElement Describe(AppEdgeRequest request, AppUploadForm? form = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var http = request.Http;
        var rawQuery = http.Request.QueryString.Value ?? string.Empty;
        var query = rawQuery.Length > 0 && rawQuery[0] == '?' ? rawQuery[1..] : rawQuery;
        AppEdgeHeaders.ExtractGuestHeadersAndCookies(http, request.Host, out var headers, out var cookies);

        var tenant = request.Tenant is { } activeTenant
            ? new GuestTenantMeta(activeTenant.Id, activeTenant.ExternalId, activeTenant.Slug)
            : null;
        var user = request.User is { } caller
            ? new GuestUserMeta(caller.Id, caller.Email)
            : null;

        GuestUploadMeta[] uploads;
        IReadOnlyDictionary<string, string> fields;
        if (form is null)
        {
            uploads = [];
            fields = EmptyFields;
        }
        else
        {
            uploads = new GuestUploadMeta[form.Files.Count];
            for (var i = 0; i < form.Files.Count; i++)
            {
                var file = form.Files[i];
                uploads[i] = new GuestUploadMeta(
                    file.Field,
                    file.FileName,
                    file.Key,
                    file.Bucket,
                    file.SizeBytes,
                    file.Sha256,
                    file.ContentType);
            }

            fields = form.Fields;
        }

        var meta = new GuestRequestMeta(
            Id: AppEdgeHeaders.EnsureRequestId(http),
            Method: http.Request.Method,
            Path: request.Path,
            Query: query,
            Headers: headers,
            Cookies: cookies,
            Host: request.Host,
            Scheme: http.Request.Scheme,
            Mount: request.Mount,
            Ip: AppEdgeHeaders.NormalizeClientIp(http.Connection.RemoteIpAddress),
            App: request.Key.Name,
            Version: request.Release.Release.Version,
            Tenant: tenant,
            User: user,
            Uploads: uploads,
            Fields: fields,
            SharedAssets: _describeSharedAssets is not null
                ? _describeSharedAssets(request.Key, request.Manifest)
                : _sharedAssets is not null
                    ? _sharedAssets.Describe(request.Manifest, request.Key.ProjectId)
                    : EmptyFields,
            Time: _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));

        return JsonSerializer.SerializeToElement(meta, DescribeJsonOptions);
    }

    public ValueTask<AppCallResult> InvokeAsync(
        AppEdgeRequest request,
        AppTrigger trigger,
        AppCall call,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(call);

        var release = request.Release.Release;
        if (release.NeedsRedeploy || string.IsNullOrEmpty(release.ModuleSha256))
        {
            var error = new HostingError(503, "app_redeploy_required", "This application must be redeployed before it can serve requests.");
            RecordCall(request.Key, release.Version, trigger, request.Http.Request.Method, request.Path, error.Status, TimeSpan.Zero, call.Body.Length, 0, error.Code, tenantId: request.Tenant?.Id);
            return ValueTask.FromResult<AppCallResult>(error);
        }

        var incomingTraceparent = request.Http.Request.Headers.TryGetValue("traceparent", out var rawTraceparent)
            ? rawTraceparent.ToString()
            : null;
        var source = new AppModuleSource(request.Key, release.Version, release.ModuleSha256, request.Manifest);
        return ExecuteAndRecordAsync(
            source,
            trigger,
            request.User,
            request.Tenant,
            call,
            request.Http.Request.Method,
            request.Path,
            AppEdgeHeaders.EnsureRequestId(request.Http),
            incomingTraceparent,
            AppEdgeHeaders.ResolveTraceId(request.Http),
            request.Http,
            cancellationToken);
    }

    public async ValueTask<AppCallResult> InvokeCurrentAsync(
        AppKey key,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(call);

        var method = TriggerMethod(trigger);
        var path = "/" + call.Export;
        var visitor = user is not null ? "user:" + user.Id : "system:" + trigger;
        string? selector = null;
        if (key.Preview is { } scope)
        {
            if (_releaseSelector is null)
            {
                return HostingError.Missing();
            }
            var id = scope.Id.Split('/')[0];
            selector = id.Length == 64 ? id : AppPreviewAddress.Selector(id);
        }
        var lookup = _releaseSelector is not null
            ? await _releaseSelector.SelectAsync(key with { Preview = null }, selector, visitor, tenant, cancellationToken).ConfigureAwait(false)
            : await _releaseCache.GetCurrentAsync(key, cancellationToken).ConfigureAwait(false);
        var entry = lookup switch
        {
            AppReleaseLookupEntry found => (Entry: (AppReleaseLookupEntry?)found, Error: (HostingError?)null),
            HostingError error => (null, error),
        };
        if (entry.Entry is not { } releaseEntry)
        {
            RecordCall(key, string.Empty, trigger, method, path, entry.Error!.Status, TimeSpan.Zero, call.Body.Length, 0, entry.Error.Code, tenantId: tenant?.Id);
            return entry.Error;
        }

        if (releaseEntry.Key != key)
        {
            return HostingError.Missing();
        }
        if (_releaseWarmup is not null)
        {
            releaseEntry = _releaseWarmup.SelectForServing(releaseEntry, selector);
        }

        var release = releaseEntry.Release;
        if (release.NeedsRedeploy || string.IsNullOrEmpty(release.ModuleSha256))
        {
            var redeploy = new HostingError(503, "app_redeploy_required", "This application must be redeployed before it can serve requests.");
            RecordCall(key, release.Version, trigger, method, path, redeploy.Status, TimeSpan.Zero, call.Body.Length, 0, redeploy.Code, tenantId: tenant?.Id);
            return redeploy;
        }

        var manifestResult = AppEdgeManifestCache.GetOrParse(release);
        var manifest = manifestResult switch
        {
            AppManifest ready => (Manifest: (AppManifest?)ready, Error: (HostingError?)null),
            HostingError error => (null, error),
        };
        if (manifest.Manifest is null)
        {
            RecordCall(key, release.Version, trigger, method, path, manifest.Error!.Status, TimeSpan.Zero, call.Body.Length, 0, manifest.Error.Code, tenantId: tenant?.Id);
            return manifest.Error;
        }

        var tenancyOutcome = await AppEdgeTenancy.CheckAsync(_tenancyGate, key, manifest.Manifest, tenant, cancellationToken).ConfigureAwait(false);
        HostingError? tenancyError = tenancyOutcome switch
        {
            AppTenancyAllowed => null,
            AppTenantRequired => HostingError.Missing(),
            AppFeatureOff => HostingError.Missing(),
        };
        if (tenancyError is not null)
        {
            RecordCall(key, release.Version, trigger, method, path, tenancyError.Status, TimeSpan.Zero, call.Body.Length, 0, tenancyError.Code, tenantId: tenant?.Id);
            return tenancyError;
        }

        var source = new AppModuleSource(key, release.Version, release.ModuleSha256, manifest.Manifest);
        return await ExecuteAndRecordAsync(
            source,
            trigger,
            user,
            tenant,
            call,
            method,
            path,
            Guid.NewGuid().ToString("N"),
            incomingTraceparent: null,
            AppEdgeHeaders.ResolveTraceId(null),
            http: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RespondAsync(AppEdgeRequest request, AppCallResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        AppEdgeHeaders.EnsureRequestId(request.Http);
        switch (result)
        {
            case HostingError error:
                await AppEdgeResponse.WriteErrorAsync(request.Http, error, _publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
                return;
            case AppCallOutput output:
                if (AppEdgeResponse.HasDirective(output.Meta, out var directive, out var kind))
                {
                    await ExecuteDirectiveAsync(request, directive, kind, output, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await AppEdgeResponse.WriteGuestOutputAsync(request, output, _publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    public async ValueTask<bool> StillAllowedAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        await RevocationReasonAsync(request, cancellationToken).ConfigureAwait(false) is null;

    public async ValueTask<string?> RevocationReasonAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fullPath = request.Mount.Length == 0
            ? request.Path
            : request.Path == "/" ? request.Mount : request.Mount + request.Path;

        var route = await _router.ResolveAsync(request.Host, fullPath, cancellationToken).ConfigureAwait(false);
        var matched = route switch
        {
            AppRouteMatch found => found,
            AppRoutePlatform => null,
            AppRouteNotFound => null,
            AppRouteTenantNotFound => null,
            AppRouteUnavailable => null,
        };
        if (matched is null
            || matched.Key != (request.Key with { Preview = null })
            || !string.Equals(matched.Mount, request.Mount, StringComparison.Ordinal))
        {
            return "tenant_access_revoked";
        }

        if (request.Key.Preview is not null && (_releaseSelector is null || matched.PreviewVersion is null ||
            await _releaseSelector.SelectAsync(matched.Key, matched.PreviewVersion, "preview", matched.Tenant, cancellationToken).ConfigureAwait(false)
                is not AppReleaseLookupEntry selected || selected.Key != request.Key))
        {
            return "preview_expired";
        }

        if (_servingGate is not null
            && await _servingGate.CheckAppAsync(request.Key, cancellationToken).ConfigureAwait(false) != AppServing.Allowed)
        {
            return "tenant_access_revoked";
        }

        if (request.Tenant is { } expectedTenant)
        {
            if (matched.Tenant is null || !string.Equals(matched.Tenant.Id, expectedTenant.Id, StringComparison.Ordinal))
            {
                return "tenant_access_revoked";
            }

            if (_tenants is not null)
            {
                var tenantCheck = await _tenants.FromIdAsync(request.Key.ProjectId, expectedTenant.Id, cancellationToken).ConfigureAwait(false);
                var stillValid = tenantCheck switch
                {
                    AppTenant current => string.Equals(current.Id, expectedTenant.Id, StringComparison.Ordinal),
                    AppTenantMissing => false,
                    HostingError => false,
                };
                if (!stillValid)
                {
                    return "tenant_access_revoked";
                }
            }
        }

        var activeManifest = request.Manifest;
        if (request.Key.Preview is null && _releaseCache.TryGetCached(request.Key, out var cachedRelease)
            && cachedRelease is not null
            && AppEdgeManifestCache.GetOrParse(cachedRelease.Release) is AppManifest latestManifest)
        {
            activeManifest = latestManifest;
        }

        var tenancyCheck = await AppEdgeTenancy.CheckAsync(_tenancyGate, request.Key, activeManifest, request.Tenant, cancellationToken).ConfigureAwait(false);
        var tenancyAllowed = tenancyCheck switch
        {
            AppTenancyAllowed => true,
            AppTenantRequired => false,
            AppFeatureOff => false,
        };
        if (!tenancyAllowed)
        {
            return "tenant_access_revoked";
        }

        if (request.User is { } expectedUser && _resolveSession is not null)
        {
            var token = AppEdgeHeaders.ReadSessionToken(request.Http.Request);
            if (string.IsNullOrEmpty(token))
            {
                return "session_ended";
            }

            var session = await _resolveSession(matched.AuthKey, request.Key, token, cancellationToken).ConfigureAwait(false);
            var active = session switch
            {
                AppCaller current => string.Equals(current.Id, expectedUser.Id, StringComparison.Ordinal),
                AppEdgeSessionAnonymous => false,
                HostingError => false,
            };
            if (!active)
            {
                return "session_ended";
            }

            if (activeManifest.Tenancy is { Required: true }
                && (request.Tenant is null || _tenants is null
                    || !await _tenants.IsMemberAsync(matched.AuthKey, expectedUser.Id, request.Tenant.Id, cancellationToken).ConfigureAwait(false)))
            {
                return "tenant_access_revoked";
            }
        }

        return null;
    }

    internal static ResolveAppEdgeSession CreateIdentitySessionResolver(AppIdentity identity) =>
        async (authKey, appKey, token, ct) =>
        {
            if (string.IsNullOrEmpty(token))
            {
                return new AppEdgeSessionAnonymous();
            }

            if (!string.Equals(authKey.ProjectId, appKey.ProjectId, StringComparison.Ordinal))
            {
                return new AppEdgeSessionAnonymous();
            }

            var primary = await identity.ResolveSessionAsync(authKey, token, ct).ConfigureAwait(false);
            switch (primary)
            {
                case AppSession session:
                    return new AppCaller(session.User.Id, session.User.Email);
                case HostingError error:
                    return error;
                case AppSignedOut:
                    break;
            }

            if (authKey == appKey)
            {
                return new AppEdgeSessionAnonymous();
            }

            var secondary = await identity.ResolveSessionAsync(appKey, token, ct).ConfigureAwait(false);
            return secondary switch
            {
                AppSession session => new AppCaller(session.User.Id, session.User.Email),
                AppSignedOut => new AppEdgeSessionAnonymous(),
                HostingError error => error,
            };
        };

    private async ValueTask<AppCallResult> ExecuteAndRecordAsync(
        AppModuleSource source,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        string method,
        string path,
        string requestId,
        string? incomingTraceparent,
        string fallbackTraceId,
        HttpContext? http,
        CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow().AddMilliseconds(source.Manifest.Limits.TimeoutMs);
        var traceSession = source.Key.Preview is null ? _traceRecorder?.BeginInvocation(source.Key, incomingTraceparent) : null;
        var trace = traceSession?.Trace ?? new AppTrace(fallbackTraceId);
        var traceId = traceSession?.TraceId ?? fallbackTraceId;
        var invocation = new AppInvocation(source.Key, source.Version, source.Manifest, trigger, user, tenant, deadline)
        {
            Trace = trace,
        };
        if (http is not null && traceSession is not null && AppTraceRecorder.OutboundTraceparent(invocation) is { } outbound)
        {
            http.Items[W3cTraceContext.HeaderName] = outbound;
        }

        var started = _time.GetTimestamp();
        var processor = TimeSpan.Zero;

        AppCallResult result;
        try
        {
            result = await _executor.InvokeAsync(invocation, source, call, elapsed => processor = elapsed, cancellationToken).ConfigureAwait(false);
            if (http is not null)
            {
                AppBookmarks.Collect(http, invocation);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelledDuration = _time.GetElapsedTime(started);
            RecordCall(source.Key, source.Version, trigger, method, path, StatusCodes.Status499ClientClosedRequest, cancelledDuration, call.Body.Length, 0, "client_closed", processor, tenantId: tenant?.Id);
            RecordTrace(source.Key, source.Version, trigger, method, path, StatusCodes.Status499ClientClosedRequest, cancelledDuration, requestId, tenant?.Id, "client_closed", trace, traceSession);
            throw;
        }

        var duration = _time.GetElapsedTime(started);
        var errorsEnabled = source.Manifest.Observability?.Errors ?? true;
        return result switch
        {
            AppCallOutput output => FinishOutput(source, trigger, user, tenant, call, method, path, requestId, traceId, invocation.Id, duration, processor, errorsEnabled, trace, traceSession, http, output),
            HostingError error => FinishError(source, trigger, user, tenant, call, method, path, requestId, traceId, invocation.Id, duration, processor, errorsEnabled, trace, traceSession, http, error),
        };
    }

    private AppCallResult FinishOutput(
        AppModuleSource source,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        string method,
        string path,
        string requestId,
        string traceId,
        string invocationId,
        TimeSpan duration,
        TimeSpan processor,
        bool errorsEnabled,
        AppTrace trace,
        AppTraceSession? traceSession,
        HttpContext? http,
        AppCallOutput output)
    {
        var (status, errorCode) = EvaluateOutputStatus(trigger, output);
        RecordCall(source.Key, source.Version, trigger, method, path, status, duration, call.Body.Length, output.Body.Length, errorCode, processor, tenantId: tenant?.Id);
        if (errorsEnabled && status >= StatusCodes.Status500InternalServerError)
        {
            var message = string.IsNullOrEmpty(errorCode)
                ? $"Application returned HTTP {status}."
                : $"Application failed with {errorCode}.";
            RecordError(source.Key, source.Version, trigger, method, path, status, errorCode, message, requestId, traceId, tenant?.Id, user?.Id, trace, invocationId);
        }

        RecordTrace(source.Key, source.Version, trigger, method, path, status, duration, requestId, tenant?.Id, errorCode, trace, traceSession, http);
        return output;
    }

    private AppCallResult FinishError(
        AppModuleSource source,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        string method,
        string path,
        string requestId,
        string traceId,
        string invocationId,
        TimeSpan duration,
        TimeSpan processor,
        bool errorsEnabled,
        AppTrace trace,
        AppTraceSession? traceSession,
        HttpContext? http,
        HostingError error)
    {
        RecordCall(source.Key, source.Version, trigger, method, path, error.Status, duration, call.Body.Length, 0, error.Code, processor, tenantId: tenant?.Id);
        if (errorsEnabled && error.Status >= StatusCodes.Status500InternalServerError)
        {
            RecordError(source.Key, source.Version, trigger, method, path, error.Status, error.Code, error.Message, requestId, traceId, tenant?.Id, user?.Id, trace, invocationId);
        }

        RecordTrace(source.Key, source.Version, trigger, method, path, error.Status, duration, requestId, tenant?.Id, error.Code, trace, traceSession, http);
        return error;
    }

    private async ValueTask ExecuteDirectiveAsync(
        AppEdgeRequest request,
        JsonElement directive,
        string? kind,
        AppCallOutput output,
        CancellationToken cancellationToken)
    {
        AppEdgeHeaders.ApplyGuestCorsHeaders(request.Http.Response, output.Meta);
        if (!AppEdgeResponse.TryReadStatus(output.Meta, out var status)
            || status != StatusCodes.Status200OK
            || string.IsNullOrEmpty(kind)
            || string.Equals(kind, "socket", StringComparison.Ordinal)
            || !_directives.TryGetValue(kind, out var handler))
        {
            await AppEdgeResponse.WriteErrorAsync(request.Http, HostingError.Failed(), _publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (output.Meta.TryGetProperty("cookies", out var cookiesEl) && cookiesEl.ValueKind != JsonValueKind.Null)
        {
            if (!AppEdgeHeaders.TryApplyGuestCookies(request, cookiesEl, out _))
            {
                await AppEdgeResponse.WriteErrorAsync(request.Http, HostingError.Failed(), _publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await handler.ExecuteAsync(request, directive, output, cancellationToken).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyFields =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
