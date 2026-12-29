using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public sealed class AppCallModule : IAppHostModule
{
    public const string ModuleName = "ts_app_call";

    private const int MaxExportNameLength = 64;

    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly AppPlanLimits RuntimeCeiling = new(
        MaxApps: int.MaxValue,
        MemoryMb: 4096,
        Timeout: TimeSpan.FromHours(1),
        Concurrency: 1024,
        MaxUploadBytes: long.MaxValue);

    private static readonly ConditionalWeakTable<AppReleaseRecord, AppManifest> ManifestCache = new();

    private static readonly JsonSerializerOptions CallInputJsonOptions = new(HostingJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly JsonElement NullElement = CreateNullElement();

    private readonly Func<AppExecutor> _executorFactory;
    private readonly AppReleaseSelect _selectRelease;
    private readonly AppTenancyGate _tenancyGate;
    private readonly AppRegistry? _registry;
    private readonly AppLogStream _logs;
    private readonly TimeProvider _time;
    private readonly IAppCallObserver[] _observers;
    private readonly AppTraceRecorder? _traceRecorder;
    private AppExecutor? _executor;

    public AppCallModule(
        Func<AppExecutor> executorFactory,
        AppReleaseSelect selectRelease,
        AppTenancyGate tenancyGate,
        AppRegistry? registry,
        AppLogStream logs,
        TimeProvider time)
        : this(executorFactory, selectRelease, tenancyGate, registry, logs, time, [], traceRecorder: null)
    {
    }

    internal AppCallModule(
        Func<AppExecutor> executorFactory,
        AppReleaseSelect selectRelease,
        AppTenancyGate tenancyGate,
        AppRegistry? registry,
        AppLogStream logs,
        TimeProvider time,
        IAppCallObserver[] observers,
        AppTraceRecorder? traceRecorder)
    {
        ArgumentNullException.ThrowIfNull(executorFactory);
        ArgumentNullException.ThrowIfNull(selectRelease);
        ArgumentNullException.ThrowIfNull(tenancyGate);
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(observers);

        _executorFactory = executorFactory;
        _selectRelease = selectRelease;
        _tenancyGate = tenancyGate;
        _registry = registry;
        _logs = logs;
        _time = time;
        _observers = observers;
        _traceRecorder = traceRecorder;
    }

    internal static AppCallModule Create(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var selector = services.GetRequiredService<IAppReleaseSelector>();
        var observers = services.GetServices<IAppCallObserver>().Where(static item => item is not null).ToArray();
        return new AppCallModule(
            () => services.GetRequiredService<AppExecutor>(),
            selector.SelectAsync,
            services.GetRequiredService<AppTenancyGate>(),
            services.GetService<AppRegistry>(),
            services.GetRequiredService<AppLogStream>(),
            services.GetRequiredService<TimeProvider>(),
            observers,
            traceRecorder: services.GetService<AppTraceRecorder>());
    }

    public string Name => ModuleName;

    public ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (invocation.Trigger == AppTrigger.Describe)
        {
            return ValueTask.FromResult<HostCallResult>(
                HostFailure.Forbidden("App calls are not allowed during describe_manifest."));
        }

        return request.Op switch
        {
            "call" => ValueTask.FromResult(ExecuteCall(invocation, request, cancellationToken)),
            "registry" => ExecuteRegistryAsync(invocation, cancellationToken),
            _ => ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Unsupported app call operation.")),
        };
    }

    private async ValueTask<HostCallResult> ExecuteRegistryAsync(
        AppInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (_registry is null)
        {
            return HostFailure.Unavailable("The app registry is temporarily unavailable.");
        }

        try
        {
            var outcome = await _registry.ListAsync(
                invocation.Key.ProjectId,
                invocation.Tenant,
                invocation.User,
                cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                AppRegistryList list => new HostAnswer(AppRegistry.ToHostResult(list)),
                HostingError { Status: 400 } => HostFailure.Invalid("The registry request is invalid."),
                HostingError => HostFailure.Unavailable("The app registry is temporarily unavailable."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private HostCallResult ExecuteCall(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("App call meta must be a JSON object.");
        }

        if (HasCrossProjectOverride(request.Meta, invocation.Key.ProjectId))
        {
            return HostFailure.Forbidden("Cross-project app calls are not allowed.");
        }

        if (!TryReadRequiredString(request.Meta, "app", out var appName) || !AppOrigins.IsValidName(appName))
        {
            return HostFailure.Invalid("The target app name is invalid.");
        }

        if (!TryReadRequiredString(request.Meta, "export", out var exportName) || !IsExportName(exportName))
        {
            return HostFailure.Invalid("The target export name is invalid.");
        }

        if (IsReservedExport(exportName))
        {
            return HostFailure.Forbidden("The requested export cannot be called.");
        }

        if (request.Body.Length > AppPlatformLimits.MaxHostCallBytes)
        {
            return HostFailure.Limit("The app call body exceeds the maximum size.");
        }

        if (invocation.Depth >= AppPlatformLimits.MaxCallDepth)
        {
            return HostFailure.Limit("Maximum nested app call depth exceeded.");
        }

        var targetKey = new AppKey(invocation.Key.ProjectId, appName);
        var rootRequestId = GetRootRequestId(invocation);
        var started = _time.GetTimestamp();
        var visitor = invocation.User?.Id ?? invocation.Tenant?.Id ?? string.Empty;

        AppReleaseLookupResult selected;
        try
        {
            selected = AwaitInline(_selectRelease(targetKey, null, visitor, invocation.Tenant, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordFailurePair(invocation, targetKey, string.Empty, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 504, "app_timeout", logTarget: false);
            return HostFailure.Timeout();
        }

        var lookup = selected switch
        {
            AppReleaseLookupEntry found => (Entry: (AppReleaseLookupEntry?)found, Error: (HostingError?)null),
            HostingError error => (null, error),
        };
        if (lookup.Entry is null)
        {
            var err = lookup.Error!;
            RecordFailurePair(invocation, targetKey, string.Empty, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, err.Status, err.Code, logTarget: false);
            return MapHostingError(err);
        }

        var release = lookup.Entry.Release;
        if (release.NeedsRedeploy || string.IsNullOrEmpty(release.ModuleSha256))
        {
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 503, "app_redeploy_required", logTarget: true);
            return HostFailure.Unavailable("The target application is not ready.");
        }

        var manifestResult = GetOrParseManifest(release);
        var targetManifest = manifestResult switch
        {
            AppManifest ready => (Manifest: (AppManifest?)ready, Error: (HostingError?)null),
            HostingError error => (null, error),
        };
        if (targetManifest.Manifest is null)
        {
            var err = targetManifest.Error!;
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, err.Status, err.Code, logTarget: true);
            return MapHostingError(err);
        }

        var manifest = targetManifest.Manifest;

        AppTenancyOutcome tenancyOutcome;
        try
        {
            tenancyOutcome = AwaitInline(_tenancyGate.CheckAsync(targetKey, manifest, invocation.Tenant, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 504, "app_timeout", logTarget: true);
            return HostFailure.Timeout();
        }

        var tenancyDenied = tenancyOutcome switch
        {
            AppTenancyAllowed => (HostFailure?)null,
            AppTenantRequired => HostFailure.Forbidden("The target application is not enabled for this tenant."),
            AppFeatureOff => HostFailure.Forbidden("The target application is not enabled for this tenant."),
        };
        if (tenancyDenied is not null)
        {
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 403, "tenancy_denied", logTarget: true);
            return tenancyDenied;
        }

        if (!IsExposed(manifest.Exposes, exportName))
        {
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 403, "export_not_exposed", logTarget: true);
            return HostFailure.Forbidden("The requested export is not exposed by the target application.");
        }

        var now = _time.GetUtcNow();
        var remaining = invocation.Deadline - now;
        if (remaining <= TimeSpan.Zero || cancellationToken.IsCancellationRequested)
        {
            RecordFailurePair(invocation, targetKey, release.Version, exportName, rootRequestId, started, TimeSpan.Zero, request.Body.Length, 504, "app_timeout", logTarget: true);
            return HostFailure.Timeout();
        }

        var targetTimeout = TimeSpan.FromMilliseconds(Math.Max(1, manifest.Limits.TimeoutMs));
        var effectiveTimeout = remaining < targetTimeout ? remaining : targetTimeout;
        var childDeadline = now + effectiveTimeout;

        var childTraceSession = _traceRecorder?.BeginChildInvocation(invocation);
        var childInvocation = new AppInvocation(
            targetKey,
            release.Version,
            manifest,
            AppTrigger.AppCall,
            invocation.User,
            invocation.Tenant,
            childDeadline)
        {
            Caller = invocation,
            Trace = childTraceSession?.Trace ?? invocation.Trace,
        };

        var payload = request.Meta.TryGetProperty("payload", out var payloadElement)
            ? payloadElement
            : NullElement;
        var calleeMeta = BuildCalleeMeta(invocation, payload);
        var source = new AppModuleSource(targetKey, release.Version, release.ModuleSha256, manifest);
        var call = new AppCall(exportName, calleeMeta, request.Body);

        var processor = TimeSpan.Zero;
        var executor = ResolveExecutor();
        var callResult = executor.InvokeNested(
            childInvocation,
            source,
            call,
            cpu => processor = cpu,
            cancellationToken);

        return callResult switch
        {
            AppCallOutput output => CompleteCallOutput(invocation, targetKey, release.Version, exportName, rootRequestId, started, processor, request.Body.Length, childTraceSession, output),
            HostingError error => CompleteCallError(invocation, targetKey, release.Version, exportName, rootRequestId, started, processor, request.Body.Length, childTraceSession, error),
        };
    }

    private HostCallResult CompleteCallOutput(
        AppInvocation invocation,
        AppKey targetKey,
        string targetVersion,
        string exportName,
        string rootRequestId,
        long started,
        TimeSpan processor,
        long requestBytes,
        AppTraceSession? childTraceSession,
        AppCallOutput output)
    {
        if (output.Body.Length > AppPlatformLimits.MaxHostCallBytes)
        {
            RecordFailurePair(invocation, targetKey, targetVersion, exportName, rootRequestId, started, processor, requestBytes, 502, "app_response_too_large", logTarget: true);
            CompleteChildTrace(childTraceSession, targetKey, targetVersion, exportName, 502, started, "app_response_too_large");
            return HostFailure.Limit("The target application response exceeds the maximum size.");
        }

        var resultEnvelope = WrapResultEnvelope(output.Meta);
        RecordSuccessPair(invocation, targetKey, targetVersion, exportName, rootRequestId, started, processor, requestBytes, output.Body.Length);
        CompleteChildTrace(childTraceSession, targetKey, targetVersion, exportName, 200, started, errorCode: null);
        return new HostAnswer(resultEnvelope, output.Body);
    }

    private HostCallResult CompleteCallError(
        AppInvocation invocation,
        AppKey targetKey,
        string targetVersion,
        string exportName,
        string rootRequestId,
        long started,
        TimeSpan processor,
        long requestBytes,
        AppTraceSession? childTraceSession,
        HostingError error)
    {
        RecordFailurePair(invocation, targetKey, targetVersion, exportName, rootRequestId, started, processor, requestBytes, error.Status, error.Code, logTarget: true);
        CompleteChildTrace(childTraceSession, targetKey, targetVersion, exportName, error.Status, started, error.Code);
        return MapHostingError(error);
    }

    private void CompleteChildTrace(
        AppTraceSession? session,
        AppKey targetKey,
        string targetVersion,
        string exportName,
        int status,
        long started,
        string? errorCode)
    {
        if (_traceRecorder is null || session is null)
        {
            return;
        }

        try
        {
            _traceRecorder.Complete(new AppTraceCompletion(
                session,
                targetKey,
                targetVersion,
                AppTrigger.AppCall,
                "CALL",
                "/" + exportName,
                status,
                _time.GetElapsedTime(started),
                errorCode));
        }
        catch (Exception)
        {
        }
    }

    private AppExecutor ResolveExecutor()
    {
        if (Volatile.Read(ref _executor) is { } existing)
        {
            return existing;
        }

        var created = _executorFactory();
        return Interlocked.CompareExchange(ref _executor, created, null) ?? created;
    }

    private void RecordSuccessPair(
        AppInvocation caller,
        AppKey targetKey,
        string targetVersion,
        string exportName,
        string rootRequestId,
        long started,
        TimeSpan processor,
        long requestBytes,
        long responseBytes)
    {
        var duration = _time.GetElapsedTime(started);
        var durationMs = (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue);
        var depthText = (caller.Depth + 1).ToString(CultureInfo.InvariantCulture);
        var durationText = durationMs.ToString(CultureInfo.InvariantCulture);

        _logs.RecordCall(targetKey, "CALL", "/" + exportName, 200, durationMs, AppTrigger.AppCall, targetVersion, tenantId: caller.Tenant?.Id);
        _logs.RecordGuestLine(
            targetKey,
            AppLogLevel.Info,
            $"app_call inbound {caller.Key.Name}->{targetKey.Name}.{exportName} 200",
            new Dictionary<string, string>(7, StringComparer.Ordinal)
            {
                ["requestId"] = rootRequestId,
                ["direction"] = "inbound",
                ["caller"] = caller.Key.Name,
                ["export"] = exportName,
                ["status"] = "200",
                ["durationMs"] = durationText,
                ["depth"] = depthText,
            },
            rootRequestId,
            targetVersion, tenantId: caller.Tenant?.Id);

        _logs.RecordGuestLine(
            caller.Key,
            AppLogLevel.Info,
            $"app_call outbound {caller.Key.Name}->{targetKey.Name}.{exportName} 200",
            new Dictionary<string, string>(7, StringComparer.Ordinal)
            {
                ["requestId"] = rootRequestId,
                ["direction"] = "outbound",
                ["target"] = targetKey.Name,
                ["export"] = exportName,
                ["status"] = "200",
                ["durationMs"] = durationText,
                ["depth"] = depthText,
            },
            rootRequestId,
            caller.Version, caller.Tenant?.Id);

        NotifyObservers(targetKey, targetVersion, 200, duration, processor, requestBytes, responseBytes, errorCode: null);
    }

    private void RecordFailurePair(
        AppInvocation caller,
        AppKey targetKey,
        string targetVersion,
        string exportName,
        string rootRequestId,
        long started,
        TimeSpan processor,
        long requestBytes,
        int status,
        string errorCode,
        bool logTarget)
    {
        var duration = _time.GetElapsedTime(started);
        var durationMs = (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue);
        var depthText = (caller.Depth + 1).ToString(CultureInfo.InvariantCulture);
        var durationText = durationMs.ToString(CultureInfo.InvariantCulture);
        var statusText = status.ToString(CultureInfo.InvariantCulture);

        if (logTarget)
        {
            _logs.RecordCall(targetKey, "CALL", "/" + exportName, status, durationMs, AppTrigger.AppCall, targetVersion, errorCode, caller.Tenant?.Id);
            _logs.RecordGuestLine(
                targetKey,
                AppLogLevel.Warn,
                $"app_call inbound {caller.Key.Name}->{targetKey.Name}.{exportName} {statusText}",
                new Dictionary<string, string>(8, StringComparer.Ordinal)
                {
                    ["requestId"] = rootRequestId,
                    ["direction"] = "inbound",
                    ["caller"] = caller.Key.Name,
                    ["export"] = exportName,
                    ["status"] = statusText,
                    ["durationMs"] = durationText,
                    ["depth"] = depthText,
                    ["error"] = errorCode,
                },
                rootRequestId,
                targetVersion, tenantId: caller.Tenant?.Id);

            NotifyObservers(targetKey, targetVersion, status, duration, processor, requestBytes, 0, errorCode);
        }

        _logs.RecordGuestLine(
            caller.Key,
            AppLogLevel.Warn,
            $"app_call outbound {caller.Key.Name}->{targetKey.Name}.{exportName} {statusText}",
            new Dictionary<string, string>(8, StringComparer.Ordinal)
            {
                ["requestId"] = rootRequestId,
                ["direction"] = "outbound",
                ["target"] = targetKey.Name,
                ["export"] = exportName,
                ["status"] = statusText,
                ["durationMs"] = durationText,
                ["depth"] = depthText,
                ["error"] = errorCode,
            },
            rootRequestId,
            caller.Version, caller.Tenant?.Id);
    }

    private void NotifyObservers(
        AppKey key,
        string version,
        int status,
        TimeSpan duration,
        TimeSpan processor,
        long requestBytes,
        long responseBytes,
        string? errorCode)
    {
        if (_observers.Length == 0)
        {
            return;
        }

        var measure = new AppCallMeasure(
            key,
            version,
            AppTrigger.AppCall,
            status,
            duration,
            processor > TimeSpan.Zero ? processor : duration,
            requestBytes,
            responseBytes,
            errorCode);

        for (var i = 0; i < _observers.Length; i++)
        {
            try
            {
                _observers[i].Observe(measure);
            }
            catch (Exception)
            {
            }
        }
    }

    private static JsonElement BuildCalleeMeta(AppInvocation caller, JsonElement payload)
    {
        var user = caller.User is { } u ? new CalleeUser(u.Id, u.Email) : null;
        var tenant = caller.Tenant is { } t ? new CalleeTenant(t.Id, t.ExternalId, t.Slug) : null;
        var input = new CalleeInput(payload, new CalleeCaller(caller.Key.Name), user, tenant);
        return JsonSerializer.SerializeToElement(input, CallInputJsonOptions);
    }

    private static JsonElement WrapResultEnvelope(JsonElement outputMeta)
    {
        var resultValue = outputMeta.ValueKind == JsonValueKind.Object
            && outputMeta.TryGetProperty("result", out var existing)
            ? existing
            : outputMeta;
        return JsonSerializer.SerializeToElement(new CallResultEnvelope(resultValue), CallInputJsonOptions);
    }

    private static HostFailure MapHostingError(HostingError error) => error.Code switch
    {
        "app_timeout" => HostFailure.Timeout(),
        "app_busy" => HostFailure.Unavailable("The target application is busy."),
        "app_storage_unavailable" => HostFailure.Unavailable("The target application is temporarily unavailable."),
        "app_redeploy_required" => HostFailure.Unavailable("The target application is not ready."),
        "app_not_found" => HostFailure.Missing("The target application was not found."),
        "app_missing_export" => HostFailure.Missing("The target export was not found."),
        "app_memory_limit" => HostFailure.Limit("The target application exceeded its memory limit."),
        "app_call_depth_exceeded" => HostFailure.Limit("Maximum nested app call depth exceeded."),
        "invalid_app" => HostFailure.Invalid("The app call request is invalid."),
        _ => new HostFailure("internal", "The target application failed."),
    };

    private static AppManifestResult GetOrParseManifest(AppReleaseRecord release)
    {
        if (release.NeedsRedeploy || release.Manifest is not { ValueKind: JsonValueKind.Object } json)
        {
            return new HostingError(503, "app_redeploy_required", "This application must be redeployed before it can serve requests.");
        }

        if (ManifestCache.TryGetValue(release, out var cached))
        {
            return cached;
        }

        var parsed = AppManifestReader.Read(json, RuntimeCeiling);
        if (parsed is AppManifest manifest)
        {
            ManifestCache.AddOrUpdate(release, manifest);
        }

        return parsed;
    }

    private static bool HasCrossProjectOverride(JsonElement meta, string currentProjectId)
    {
        if (TryReadNonNullString(meta, "projectId", out var projectId)
            && !string.Equals(projectId, currentProjectId, StringComparison.Ordinal))
        {
            return true;
        }

        if (TryReadNonNullString(meta, "project", out var project)
            && !string.Equals(project, currentProjectId, StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool TryReadNonNullString(JsonElement meta, string property, out string value)
    {
        if (meta.TryGetProperty(property, out var element) && element.ValueKind != JsonValueKind.Null)
        {
            value = element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadRequiredString(JsonElement meta, string property, out string value)
    {
        if (meta.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsExportName(string value) =>
        value.Length is >= 1 and <= MaxExportNameLength
        && char.IsAsciiLetterLower(value[0])
        && (value.Length == 1 || value.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0);

    private static bool IsReservedExport(string name) =>
        name is "handle" or "render" or "before_upload" or "describe_manifest"
        || name.StartsWith("on_", StringComparison.Ordinal)
        || name.StartsWith("payment_", StringComparison.Ordinal);

    private static bool IsExposed(IReadOnlyList<string> exposes, string exportName)
    {
        for (var i = 0; i < exposes.Count; i++)
        {
            if (string.Equals(exposes[i], exportName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetRootRequestId(AppInvocation invocation)
    {
        var current = invocation;
        while (current.Caller is { } parent)
        {
            current = parent;
        }

        return current.Id;
    }

    private static T AwaitInline<T>(ValueTask<T> task) =>
        task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();

    private static JsonElement CreateNullElement()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }

    private sealed record CalleeCaller(string App);

    private sealed record CalleeUser(
        string Id,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email);

    private sealed record CalleeTenant(string Id, string ExternalId, string? Slug);

    private sealed record CalleeInput(
        JsonElement Payload,
        CalleeCaller Caller,
        CalleeUser? User,
        CalleeTenant? Tenant);

    private sealed record CallResultEnvelope(JsonElement Result);
}

internal sealed class AppCallFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.TryAddSingleton(AppCallModule.Create);
    }
}
