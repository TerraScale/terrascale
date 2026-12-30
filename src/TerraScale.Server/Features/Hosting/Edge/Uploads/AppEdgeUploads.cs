using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Hosting.Files;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Uploads;

internal sealed partial class AppEdgeUploads(
    IAppEdgeInvoker invoker,
    AppUploadTarget uploads,
    ReplicationCoordinator coordinator,
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PlatformEventBus events,
    TimeProvider time,
    Abuse.AppAbuseAccounts accounts,
    ILogger<AppEdgeUploads> logger) : IAppEdgeStage
{
    public const int StageOrder = 20;
    public const int MaxBoundaryLength = 128;
    public const int MaxFiles = 32;
    public const int MaxFields = 64;
    public const int MaxFieldNameBytes = 128;
    public const int MaxFieldValueBytes = 16 * 1024;
    public const int MaxTotalFieldBytes = 64 * 1024;
    public const int MaxFileNameLength = 255;

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    public int Order => StageOrder;

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var binding = MatchBinding(request);
        if (binding is null)
        {
            return false;
        }

        var accessError = await CheckAccessAsync(request, binding, cancellationToken).ConfigureAwait(false);
        if (accessError is { } rejection)
        {
            await rejection.ExecuteAsync(request.Http).ConfigureAwait(false);
            return true;
        }

        if (request.Http.Response.HasStarted)
        {
            return true;
        }

        var bytes = Math.Min(request.Http.Request.ContentLength ?? binding.MaxBytes, binding.MaxBytes);
        if (await accounts.CheckUploadAsync(request.Key.ProjectId, bytes, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            request.Http.Response.Headers.RetryAfter = refusal.RetryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WriteErrorAsync(request.Http, 429, "rate_limited", refusal.Message, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (!TryGetBoundary(request.Http.Request.ContentType, out var boundary, out var boundaryError))
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", boundaryError, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (boundary is null)
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status400BadRequest, "invalid_multipart", boundaryError, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (!request.Manifest.Buckets.TryGetValue(binding.Bucket, out var bucketBinding)
            || bucketBinding.Access != AppAccess.Write
            || bucketBinding.Scope == AppDataScope.Shared)
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status403Forbidden, "forbidden", "The upload bucket is not writable.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var bodyLimit = RequestBodyLimits.UploadBytes(binding.MaxBytes);
        if (request.Http.Request.ContentLength is { } declaredLength && declaredLength > bodyLimit)
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status413PayloadTooLarge, "upload_too_large", TooLargeMessage(binding.MaxBytes), cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (request.Http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = bodyLimit;
        }

        await ProcessUploadAsync(request, binding, boundary, bodyLimit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async ValueTask ProcessUploadAsync(
        AppEdgeRequest request,
        AppUploadBinding binding,
        string boundary,
        long bodyLimit,
        CancellationToken cancellationToken)
    {
        var stored = new List<AppUploadedFile>();
        var storedRecords = new List<FileObjectRecord>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var committed = false;

        var invocation = new AppInvocation(
            request.Key,
            request.Release.Release.Version,
            request.Manifest,
            AppTrigger.Upload,
            request.User,
            request.Tenant,
            time.GetUtcNow().AddMilliseconds(Math.Max(1, request.Manifest.Limits.TimeoutMs)));

        try
        {
            await using var bodyStream = new AppUploadBodyStream(request.Http.Request.Body, bodyLimit, time);
            var slot = coordinator.BeginCommitScope();
            var parseError = await AppUploadMultipart.ReadAndStoreAsync(
                bodyStream,
                boundary,
                binding,
                invocation,
                uploads,
                stored,
                storedRecords,
                fields,
                cancellationToken).ConfigureAwait(false);

            if (parseError is not null)
            {
                await CleanupStoredAsync(invocation, binding.Bucket, stored, storedRecords).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested && !request.Http.Response.HasStarted)
                {
                    await WriteErrorAsync(request.Http, parseError.Status, parseError.Code, parseError.Message, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            AppBookmarks.Record(invocation, slot, FileCatalogStore.BookmarkDatabaseKey);
            AppBookmarks.Collect(request.Http, invocation);
            var form = new AppUploadForm(stored, fields);
            var meta = invoker.Describe(request, form);
            var callResult = await invoker.InvokeAsync(request, AppTrigger.Upload, new AppCall("handle", meta), cancellationToken).ConfigureAwait(false);

            var shouldDelete = callResult switch
            {
                HostingError => true,
                AppCallOutput output => ReadStatus(output.Meta) is not (>= 100 and < 400),
            };

            if (shouldDelete)
            {
                await CleanupStoredAsync(invocation, binding.Bucket, stored, storedRecords).ConfigureAwait(false);
            }
            else
            {
                committed = true;
            }

            if (!cancellationToken.IsCancellationRequested && !request.Http.Response.HasStarted)
            {
                await invoker.RespondAsync(request, callResult, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!committed)
            {
                await CleanupStoredAsync(invocation, binding.Bucket, stored, storedRecords).ConfigureAwait(false);
            }

            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (ex is BadHttpRequestException bad)
            {
                if (!request.Http.Response.HasStarted)
                {
                    var code = bad.StatusCode switch
                    {
                        StatusCodes.Status408RequestTimeout => "request_timeout",
                        StatusCodes.Status413PayloadTooLarge => "upload_too_large",
                        _ => "invalid_multipart",
                    };
                    var message = bad.StatusCode == StatusCodes.Status413PayloadTooLarge
                        ? TooLargeMessage(binding.MaxBytes)
                        : bad.Message;
                    await WriteErrorAsync(request.Http, bad.StatusCode, code, message, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            LogUploadFailed(logger, ex, request.Key.ProjectId, request.Key.Name);
            if (!request.Http.Response.HasStarted)
            {
                await WriteErrorAsync(request.Http, StatusCodes.Status500InternalServerError, "upload_failed", "The upload could not be completed.", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<UploadRejection?> CheckAccessAsync(
        AppEdgeRequest request,
        AppUploadBinding binding,
        CancellationToken cancellationToken)
    {
        switch (binding.Access)
        {
            case AppUploadAccess.Public:
                return null;

            case AppUploadAccess.User:
                if (request.User is null)
                {
                    return UploadRejection.Json(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in is required to upload files.");
                }

                return EvaluateSameOrigin(request.Http.Request);

            case AppUploadAccess.Authorize:
                if (request.User is not null || HasAnyCookie(request.Http.Request))
                {
                    if (EvaluateSameOrigin(request.Http.Request) is { } csrfError)
                    {
                        return csrfError;
                    }
                }

                var meta = invoker.Describe(request);
                var result = await invoker.InvokeAsync(request, AppTrigger.Upload, new AppCall("before_upload", meta), cancellationToken).ConfigureAwait(false);
                var allowed = result switch
                {
                    HostingError => false,
                    AppCallOutput output => ReadStatus(output.Meta) == StatusCodes.Status200OK,
                };
                if (allowed)
                {
                    return null;
                }

                return UploadRejection.FromCall(invoker, request, result, cancellationToken);

            default:
                return UploadRejection.Json(StatusCodes.Status403Forbidden, "forbidden", "Upload access is not configured.");
        }
    }

    internal static UploadRejection? EvaluateSameOrigin(HttpRequest request) =>
        AppUrlRules.AllowsPost(request, api: false)
            ? null
            : UploadRejection.Json(StatusCodes.Status403Forbidden, "csrf_blocked", "Upload requests must come from this app host.");

    private static bool HasAnyCookie(HttpRequest request)
    {
        if (request.Cookies.Count > 0)
        {
            return true;
        }

        for (var i = 0; i < request.Headers.Cookie.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(request.Headers.Cookie[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static AppUploadBinding? MatchBinding(AppEdgeRequest request)
    {
        var uploadsList = request.Manifest.Uploads;
        if (uploadsList.Count == 0)
        {
            return null;
        }

        var method = request.Http.Request.Method;
        var isPost = HttpMethods.IsPost(method);
        var isOtherWrite = (HttpMethods.IsPut(method) || HttpMethods.IsPatch(method)) && IsMultipartContentType(request.Http.Request.ContentType);
        if (!isPost && !isOtherWrite)
        {
            return null;
        }

        var path = NormalizePath(request.Path);
        for (var i = 0; i < uploadsList.Count; i++)
        {
            if (string.Equals(uploadsList[i].Path, path, StringComparison.Ordinal))
            {
                return uploadsList[i];
            }
        }

        return null;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "/")
        {
            return "/";
        }

        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private static bool IsMultipartContentType(string? contentType) =>
        !string.IsNullOrEmpty(contentType)
        && MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && string.Equals(parsed.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetBoundary(string? contentType, out string? boundary, out string error)
    {
        boundary = null;
        if (string.IsNullOrEmpty(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            || !string.Equals(parsed.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            error = "Uploads must use multipart/form-data.";
            return false;
        }

        var raw = HeaderUtilities.RemoveQuotes(parsed.Boundary).Value;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxBoundaryLength)
        {
            error = "Missing or invalid multipart boundary.";
            return true;
        }

        boundary = raw;
        error = string.Empty;
        return true;
    }

    private static int ReadStatus(JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return StatusCodes.Status502BadGateway;
        }

        if (!meta.TryGetProperty("status", out var statusElement))
        {
            return StatusCodes.Status502BadGateway;
        }

        return statusElement.ValueKind == JsonValueKind.Number && statusElement.TryGetInt32(out var status)
            ? status
            : StatusCodes.Status502BadGateway;
    }

    private async ValueTask CleanupStoredAsync(
        AppInvocation invocation,
        string bucketBinding,
        List<AppUploadedFile> stored,
        List<FileObjectRecord> storedRecords)
    {
        if (storedRecords.Count == 0)
        {
            return;
        }

        var guestKeys = new string[stored.Count];
        for (var i = 0; i < stored.Count; i++)
        {
            guestKeys[i] = stored[i].Key;
        }

        var records = storedRecords.ToArray();
        stored.Clear();
        storedRecords.Clear();
        using var cts = new CancellationTokenSource(CleanupTimeout, time);
        await AppUploadMultipart.DeleteStoredRecordsAsync(
            system,
            billing,
            catalog,
            files,
            events,
            time,
            logger,
            invocation,
            bucketBinding,
            guestKeys,
            records,
            cts.Token).ConfigureAwait(false);
    }

    internal static string TooLargeMessage(long maxBytes) =>
        string.Create(CultureInfo.InvariantCulture, $"Choose smaller files. The combined file size limit is {maxBytes:N0} bytes per upload.");

    private static Task WriteErrorAsync(HttpContext http, int status, string code, string message, CancellationToken cancellationToken)
    {
        RequestErrorContext.SetCode(http, code);
        http.Response.StatusCode = status;
        http.Response.Headers.CacheControl = "no-store";
        return http.Response.WriteAsJsonAsync(
            new ApiError(code, message, http.TraceIdentifier),
            ServerJson.Options,
            contentType: null,
            cancellationToken);
    }

    internal readonly record struct UploadRejection(Func<HttpContext, Task> Execute)
    {
        public Task ExecuteAsync(HttpContext http) => Execute(http);

        public static UploadRejection Json(int status, string code, string message) =>
            new(http => WriteErrorAsync(http, status, code, message, http.RequestAborted));

        public static UploadRejection FromCall(IAppEdgeInvoker invoker, AppEdgeRequest request, AppCallResult result, CancellationToken cancellationToken) =>
            new(_ => invoker.RespondAsync(request, result, cancellationToken).AsTask());
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "App upload failed for app {ProjectId}/{AppName}.")]
    private static partial void LogUploadFailed(ILogger logger, Exception ex, string projectId, string appName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete rolled-back upload in project {ProjectId}.")]
    internal static partial void LogCleanupItemFailed(ILogger logger, Exception ex, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to clean up rolled-back uploads in project {ProjectId}.")]
    internal static partial void LogCleanupFailed(ILogger logger, Exception ex, string projectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refused to delete rolled-back upload because storage key could not be resolved for project {ProjectId}/{AppName} binding {BucketBinding}.")]
    internal static partial void LogCleanupKeyUnresolved(ILogger logger, string projectId, string appName, string bucketBinding);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refused to delete rolled-back upload because resolved storage key did not match recorded object for project {ProjectId}/{AppName} binding {BucketBinding}.")]
    internal static partial void LogCleanupKeyMismatch(ILogger logger, string projectId, string appName, string bucketBinding);
}
