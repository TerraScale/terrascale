using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed record GuestTenantMeta(string Id, string ExternalId, string? Slug);

internal sealed record GuestUserMeta(
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email);

internal sealed record GuestUploadMeta(
    string Field,
    string FileName,
    string Key,
    string Bucket,
    long SizeBytes,
    string Sha256,
    string ContentType);

internal sealed record GuestRequestMeta(
    string Id,
    string Method,
    string Path,
    string Query,
    List<string[]> Headers,
    Dictionary<string, string> Cookies,
    string Host,
    string Scheme,
    string Mount,
    string Ip,
    string App,
    string Version,
    GuestTenantMeta? Tenant,
    GuestUserMeta? User,
    GuestUploadMeta[] Uploads,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, string> SharedAssets,
    string Time);

internal readonly record struct AppEdgeSessionAnonymous;
internal readonly union AppEdgeSessionOutcome(AppCaller, AppEdgeSessionAnonymous, HostingError);

internal delegate ValueTask<AppEdgeSessionOutcome> ResolveAppEdgeSession(
    AppKey authKey,
    AppKey appKey,
    string token,
    CancellationToken cancellationToken);

internal delegate IReadOnlyDictionary<string, string> DescribeAppSharedAssets(
    AppKey key,
    AppManifest manifest);

internal sealed record AppEdgeErrorReport(
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    string Method,
    string RoutePath,
    int Status,
    string? ErrorCode,
    string RequestId,
    string TraceId,
    string? TenantId,
    string? UserId,
    AppTrace? Trace);

internal interface IAppEdgeErrorSink
{
    void Record(AppEdgeErrorReport report);
}

internal sealed record AppEdgeTraceReport(
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    string Method,
    string RoutePath,
    int Status,
    TimeSpan Duration,
    string RequestId,
    string? TenantId,
    string? ErrorCode,
    AppTrace Trace);

internal interface IAppEdgeTraceSink
{
    void Record(AppEdgeTraceReport report);
}

internal static class AppEdgeManifestCache
{
    private static readonly AppPlanLimits RuntimeCeiling = new(
        MaxApps: int.MaxValue,
        MemoryMb: 4096,
        Timeout: TimeSpan.FromHours(1),
        Concurrency: 1024,
        MaxUploadBytes: long.MaxValue);

    private static readonly ConditionalWeakTable<AppReleaseRecord, AppManifest> Cache = new();

    internal static AppManifestResult GetOrParse(AppReleaseRecord release)
    {
        if (release.NeedsRedeploy || release.Manifest is not { ValueKind: JsonValueKind.Object } json)
        {
            return new HostingError(503, "app_redeploy_required", "This application must be redeployed before it can serve requests.");
        }

        if (Cache.TryGetValue(release, out var cached))
        {
            return cached;
        }

        var parsed = AppManifestReader.Read(json, RuntimeCeiling);
        if (parsed is AppManifest manifest)
        {
            Cache.AddOrUpdate(release, manifest);
        }

        return parsed;
    }
}

internal static class AppEdgeTenancy
{
    internal static ValueTask<AppTenancyOutcome> CheckAsync(
        AppTenancyGate? gate,
        AppKey key,
        AppManifest manifest,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        if (manifest.Tenancy is not { Required: true } tenancy)
        {
            return ValueTask.FromResult<AppTenancyOutcome>(new AppTenancyAllowed());
        }

        if (tenant is null)
        {
            return ValueTask.FromResult<AppTenancyOutcome>(new AppTenantRequired());
        }

        if (gate is null)
        {
            return ValueTask.FromResult<AppTenancyOutcome>(
                string.IsNullOrWhiteSpace(tenancy.Feature)
                    ? new AppTenantRequired()
                    : new AppFeatureOff(tenancy.Feature));
        }

        return gate.CheckAsync(key, manifest, tenant, cancellationToken);
    }
}

internal sealed partial class AppEdgeInvoker
{
    private void RecordError(
        AppKey key,
        string version,
        AppTrigger trigger,
        string method,
        string routePath,
        int status,
        string? errorCode,
        string message,
        string requestId,
        string traceId,
        string? tenantId,
        string? userId,
        AppTrace? trace,
        string? invocationId = null)
    {
        if (key.Preview is not null)
        {
            return;
        }

        var cleanPath = StripQuery(routePath);

        if (_hostErrorSink is not null)
        {
            try
            {
                var faultText = TryReadFaultText(_logs, key, invocationId);
                var effectiveMessage = message;
                if (!string.IsNullOrWhiteSpace(faultText)
                    && (string.IsNullOrWhiteSpace(effectiveMessage)
                        || string.Equals(effectiveMessage, "The application failed.", StringComparison.Ordinal)))
                {
                    effectiveMessage = FirstLineOf(faultText);
                }

                _hostErrorSink.Capture(new ErrorCapture(
                    Key: key,
                    Version: version,
                    Trigger: trigger,
                    Type: string.IsNullOrEmpty(errorCode) ? $"http_{status}" : errorCode,
                    Message: effectiveMessage,
                    Stack: faultText,
                    Source: ErrorSource.Auto,
                    Level: ErrorLevel.Error,
                    Method: method,
                    RoutePath: cleanPath,
                    Status: status,
                    ErrorCode: errorCode,
                    TenantId: tenantId,
                    UserId: userId,
                    RequestId: requestId,
                    TraceId: traceId,
                    InvocationId: invocationId,
                    Trace: trace,
                    ErrorsEnabled: true));
            }
            catch (Exception)
            {
            }
        }

        if (_errorSink is null)
        {
            return;
        }

        try
        {
            _errorSink.Record(new AppEdgeErrorReport(
                key,
                version,
                trigger,
                method,
                cleanPath,
                status,
                errorCode,
                requestId,
                traceId,
                tenantId,
                userId,
                trace));
        }
        catch (Exception)
        {
        }
    }

    internal static string? TryReadFaultText(AppLogStream? logs, AppKey key, string? invocationId)
    {
        if (logs is null || string.IsNullOrEmpty(invocationId))
        {
            return null;
        }

        var read = logs.Read(key, Math.Min(64, logs.Limits.MaxEntriesPerApp), kind: AppLogKind.Guest);
        if (read is not AppLogStreamPage page || page.Items.Count == 0)
        {
            return null;
        }

        for (var i = page.Items.Count - 1; i >= 0; i--)
        {
            if (page.Items[i] is AppGuestLogEntry guest
                && guest.Level == AppLogLevel.Error
                && string.Equals(guest.InvocationId, invocationId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(guest.Message))
            {
                return guest.Message;
            }
        }

        return null;
    }

    internal static string FirstLineOf(string text)
    {
        var nl = text.IndexOfAny(['\r', '\n']);
        var line = nl >= 0 ? text[..nl] : text;
        return line.Length > 256 ? line[..256] : line;
    }

    private void RecordTrace(
        AppKey key,
        string version,
        AppTrigger trigger,
        string method,
        string routePath,
        int status,
        TimeSpan duration,
        string requestId,
        string? tenantId,
        string? errorCode,
        AppTrace trace,
        AppTraceSession? traceSession,
        HttpContext? http = null)
    {
        if (key.Preview is not null)
        {
            return;
        }

        var cleanPath = StripQuery(routePath);

        if (_traceRecorder is not null && traceSession is not null)
        {
            try
            {
                var decision = _traceRecorder.Complete(new AppTraceCompletion(
                    traceSession,
                    key,
                    version,
                    trigger,
                    method,
                    cleanPath,
                    status,
                    duration,
                    errorCode, tenantId));
                if (http is { Response.HasStarted: false } && AppTraceRecorder.ResponseTraceparent(traceSession, decision) is { } responseTraceparent)
                {
                    http.Response.Headers[W3cTraceContext.HeaderName] = responseTraceparent;
                }
            }
            catch (Exception)
            {
            }
        }

        if (_traceSink is null)
        {
            return;
        }

        try
        {
            _traceSink.Record(new AppEdgeTraceReport(
                key,
                version,
                trigger,
                method,
                cleanPath,
                status,
                duration,
                requestId,
                tenantId,
                errorCode,
                trace));
        }
        catch (Exception)
        {
        }
    }

    private static string StripQuery(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        var cut = path.IndexOfAny(['?', '#']);
        return cut < 0 ? path : cut == 0 ? "/" : path[..cut];
    }

    private static (int Status, string? ErrorCode) EvaluateOutputStatus(AppTrigger trigger, AppCallOutput output)
    {
        if (trigger is not (AppTrigger.Http or AppTrigger.Upload))
        {
            return (StatusCodes.Status200OK, null);
        }

        if (output.Body.Length > AppPlatformLimits.MaxResponseBytes)
        {
            return (StatusCodes.Status502BadGateway, "app_response_too_large");
        }

        if (!AppEdgeResponse.TryReadStatus(output.Meta, out var status))
        {
            return (StatusCodes.Status502BadGateway, "app_failed");
        }

        if (AppEdgeResponse.HasDirective(output.Meta, out _, out var kind))
        {
            if (status != StatusCodes.Status200OK || string.IsNullOrEmpty(kind) || string.Equals(kind, "socket", StringComparison.Ordinal))
            {
                return (StatusCodes.Status502BadGateway, "app_failed");
            }
        }

        return (status, null);
    }

    private void RecordCall(
        AppKey key,
        string version,
        AppTrigger trigger,
        string method,
        string path,
        int status,
        TimeSpan duration,
        long requestBytes,
        long responseBytes,
        string? errorCode,
        TimeSpan processor = default,
        string? tenantId = null)
    {
        var durationMs = (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue);
        _logs.RecordCall(key, method, path, status, durationMs, trigger, version, errorCode, tenantId);

        if (key.Preview is not null || _observers.Length == 0)
        {
            return;
        }

        var measure = new AppCallMeasure(
            key,
            version,
            trigger,
            status,
            duration,
            processor,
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

    private static string TriggerMethod(AppTrigger trigger) => trigger switch
    {
        AppTrigger.Http => "GET",
        AppTrigger.Upload => "POST",
        AppTrigger.Live => "LIVE",
        AppTrigger.Proxy => "PROXY",
        AppTrigger.Socket => "SOCKET",
        AppTrigger.Cron => "CRON",
        AppTrigger.Queue => "QUEUE",
        AppTrigger.Job => "JOB",
        AppTrigger.Payment => "PAYMENT",
        AppTrigger.Preflight => "PREFLIGHT",
        _ => "OTHER",
    };
}
