using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe;

internal sealed record AppCapturedError(
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    string InvocationId,
    string? TraceId,
    string? TenantId,
    string? UserId,
    string Type,
    string Message,
    string? Stack,
    string Level,
    IReadOnlyList<string>? Fingerprint,
    IReadOnlyDictionary<string, string>? Tags,
    IReadOnlyDictionary<string, string>? Extra,
    DateTimeOffset OccurredAt);

internal interface IAppTelemetryErrorSink
{
    string Capture(AppCapturedError error);
}

internal interface IAppTelemetryEventSink
{
    void Record(
        AppKey key,
        string version,
        AppTrigger trigger,
        string invocationId,
        string? traceId,
        string? tenantId,
        string? userId,
        string name,
        IReadOnlyDictionary<string, string>? properties,
        DateTimeOffset occurredAt);
}
