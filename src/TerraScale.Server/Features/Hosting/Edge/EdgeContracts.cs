using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed record AppEdgeRequest(
    HttpContext Http,
    AppKey Key,
    string Host,
    string Mount,
    string Path,
    AppReleaseLookupEntry Release,
    AppManifest Manifest,
    AppCaller? User,
    AppTenant? Tenant);

internal sealed record AppUploadedFile(
    string Field, string FileName, string Key, string Bucket, long SizeBytes, string Sha256, string ContentType);

internal sealed record AppUploadForm(IReadOnlyList<AppUploadedFile> Files, IReadOnlyDictionary<string, string> Fields);

internal interface IAppEdgeInvoker
{
    JsonElement Describe(AppEdgeRequest request, AppUploadForm? form = null);

    ValueTask<AppCallResult> InvokeAsync(AppEdgeRequest request, AppTrigger trigger, AppCall call, CancellationToken cancellationToken);

    ValueTask<AppCallResult> InvokeCurrentAsync(
        AppKey key, AppTrigger trigger, AppCaller? user, AppTenant? tenant, AppCall call, CancellationToken cancellationToken);

    ValueTask RespondAsync(AppEdgeRequest request, AppCallResult result, CancellationToken cancellationToken);

    ValueTask<bool> StillAllowedAsync(AppEdgeRequest request, CancellationToken cancellationToken);

    ValueTask<string?> RevocationReasonAsync(AppEdgeRequest request, CancellationToken cancellationToken);
}

internal interface IAppDirective
{
    string Kind { get; }

    ValueTask ExecuteAsync(AppEdgeRequest request, JsonElement directive, AppCallOutput output, CancellationToken cancellationToken);
}

internal interface IAppEdgeStage
{
    int Order { get; }

    ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken);
}

internal interface IAppReleaseSelector
{
    ValueTask<AppReleaseLookupResult> SelectAsync(
        AppKey key, string? previewVersion, string visitor, AppTenant? tenant, CancellationToken cancellationToken);
}

internal interface IAppResponseCache
{
    ValueTask<bool> TryServeAsync(AppEdgeRequest request, CancellationToken cancellationToken);

    void Store(AppEdgeRequest request, AppCallOutput output);
}

internal sealed record AppCallMeasure(
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    int Status,
    TimeSpan Duration,
    TimeSpan Processor,
    long RequestBytes,
    long ResponseBytes,
    string? ErrorCode);

internal interface IAppCallObserver
{
    void Observe(AppCallMeasure measure);
}
