using System.Globalization;

namespace TerraScale;

public sealed partial class AppsClient
{
    public Task<AppSecretListOutcome> ListSecretsAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        ListSecretsAsync(projectId, app, new AppSecretOptions(), cancellationToken);

    public Task<AppSecretListOutcome> ListSecretsAsync(
        string projectId,
        string app,
        AppSecretOptions options,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppSecretListResponse, AppSecretListOutcome>(
            $"{AppPath(projectId, app)}/{(options.Preview ? "preview-secrets" : "secrets")}",
            SdkWireJsonContext.Default.AppSecretListResponse,
            static body => body,
            cancellationToken);

    public Task<AppSecretOutcome> GetSecretAsync(
        string projectId,
        string app,
        string name,
        CancellationToken cancellationToken = default) =>
        GetSecretAsync(projectId, app, name, new AppSecretOptions(), cancellationToken);

    public Task<AppSecretOutcome> GetSecretAsync(
        string projectId,
        string app,
        string name,
        AppSecretOptions options,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppSecretMetadata, AppSecretOutcome>(
            $"{AppPath(projectId, app)}/{(options.Preview ? "preview-secrets" : "secrets")}/{SdkPath.Segment(name)}",
            SdkWireJsonContext.Default.AppSecretMetadata,
            static body => body,
            cancellationToken);

    public Task<AppSecretOutcome> SetSecretAsync(
        string projectId,
        string app,
        string name,
        PutAppSecretRequest request,
        CancellationToken cancellationToken = default) =>
        SetSecretAsync(projectId, app, name, request, new AppSecretOptions(), cancellationToken);

    public Task<AppSecretOutcome> SetSecretAsync(
        string projectId,
        string app,
        string name,
        PutAppSecretRequest request,
        AppSecretOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PutAppSecretRequest, AppSecretMetadata, AppSecretOutcome>(
            HttpMethod.Put,
            $"{AppPath(projectId, app)}/{(options.Preview ? "preview-secrets" : "secrets")}/{SdkPath.Segment(name)}",
            request,
            SdkWireJsonContext.Default.PutAppSecretRequest,
            SdkWireJsonContext.Default.AppSecretMetadata,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteAppSecretOutcome> DeleteSecretAsync(
        string projectId,
        string app,
        string name,
        CancellationToken cancellationToken = default) =>
        DeleteSecretAsync(projectId, app, name, new AppSecretOptions(), cancellationToken);

    public Task<DeleteAppSecretOutcome> DeleteSecretAsync(
        string projectId,
        string app,
        string name,
        AppSecretOptions options,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<AppSecretDeletedResponse, DeleteAppSecretOutcome>(
            $"{AppPath(projectId, app)}/{(options.Preview ? "preview-secrets" : "secrets")}/{SdkPath.Segment(name)}",
            SdkWireJsonContext.Default.AppSecretDeletedResponse,
            static body => body,
            cancellationToken);

    public Task<AppRoutesOutcome> GetRoutesAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppRoutesResponse, AppRoutesOutcome>(
            $"{AppPath(projectId, app)}/routes",
            SdkWireJsonContext.Default.AppRoutesResponse,
            static body => body,
            cancellationToken);

    public Task<AppTriggersOutcome> GetTriggersAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppTriggersResponse, AppTriggersOutcome>(
            $"{AppPath(projectId, app)}/triggers",
            SdkWireJsonContext.Default.AppTriggersResponse,
            static body => body,
            cancellationToken);

    public Task<RunAppCronOutcome> RunCronAsync(
        string projectId,
        string app,
        string cron,
        RunAppCronRequest? request = null,
        CancellationToken cancellationToken = default) =>
        request is null
            ? _transport.PostEmptyAsync<RunAppCronResponse, RunAppCronOutcome>(
                $"{AppPath(projectId, app)}/crons/{SdkPath.Segment(cron)}/run",
                SdkWireJsonContext.Default.RunAppCronResponse,
                static body => body,
                cancellationToken)
            : _transport.SendBodyAsync<RunAppCronRequest, RunAppCronResponse, RunAppCronOutcome>(
                HttpMethod.Post,
                $"{AppPath(projectId, app)}/crons/{SdkPath.Segment(cron)}/run",
                request,
                SdkWireJsonContext.Default.RunAppCronRequest,
                SdkWireJsonContext.Default.RunAppCronResponse,
                static body => body,
                cancellationToken);

    public Task<RetryAppQueueMessageOutcome> RetryQueueMessageAsync(
        string projectId,
        string app,
        string queue,
        string messageId,
        CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<RetryAppQueueMessageResponse, RetryAppQueueMessageOutcome>(
            $"{AppPath(projectId, app)}/queues/{SdkPath.Segment(queue)}/messages/{SdkPath.Segment(messageId)}/retry",
            SdkWireJsonContext.Default.RetryAppQueueMessageResponse,
            static body => body,
            cancellationToken);

    public Task<AppDeadMessageListOutcome> ListDeadMessagesAsync(
        string projectId,
        string app,
        string queue,
        int limit = 50,
        string? cursor = null,
        bool includePayload = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        return _transport.GetAsync<AppDeadMessageListResponse, AppDeadMessageListOutcome>(
            SdkPath.WithQuery(
                $"{AppPath(projectId, app)}/queues/{SdkPath.Segment(queue)}/dead",
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("cursor", cursor),
                ("payload", includePayload ? "1" : null)),
            SdkWireJsonContext.Default.AppDeadMessageListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<RetryAppDeadMessagesOutcome> RetryDeadMessagesAsync(
        string projectId,
        string app,
        string queue,
        IReadOnlyList<string> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _transport.SendBodyAsync<AppDeadMessageBatchRequest, RetryAppDeadMessagesResponse, RetryAppDeadMessagesOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/queues/{SdkPath.Segment(queue)}/dead/retry",
            new AppDeadMessageBatchRequest(ids),
            SdkWireJsonContext.Default.AppDeadMessageBatchRequest,
            SdkWireJsonContext.Default.RetryAppDeadMessagesResponse,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteAppDeadMessagesOutcome> DeleteDeadMessagesAsync(
        string projectId,
        string app,
        string queue,
        IReadOnlyList<string> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _transport.SendBodyAsync<AppDeadMessageBatchRequest, DeleteAppDeadMessagesResponse, DeleteAppDeadMessagesOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/queues/{SdkPath.Segment(queue)}/dead/delete",
            new AppDeadMessageBatchRequest(ids),
            SdkWireJsonContext.Default.AppDeadMessageBatchRequest,
            SdkWireJsonContext.Default.DeleteAppDeadMessagesResponse,
            static body => body,
            cancellationToken);
    }

    public Task<AppJobListOutcome> ListJobsAsync(
        string projectId,
        string app,
        string? state = null,
        int limit = 50,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        return _transport.GetAsync<AppJobListResponse, AppJobListOutcome>(
            SdkPath.WithQuery(
                $"{AppPath(projectId, app)}/jobs",
                ("state", state),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("cursor", cursor)),
            SdkWireJsonContext.Default.AppJobListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<CancelAppJobOutcome> CancelJobAsync(
        string projectId,
        string app,
        string jobId,
        CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<CancelAppJobResponse, CancelAppJobOutcome>(
            $"{AppPath(projectId, app)}/jobs/{SdkPath.Segment(jobId)}/cancel",
            SdkWireJsonContext.Default.CancelAppJobResponse,
            static body => body,
            cancellationToken);

    public Task<AppAssetListOutcome> ListAssetsAsync(
        string projectId,
        string app,
        string? version = null,
        string? prefix = null,
        int limit = 100,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        return _transport.GetAsync<AppAssetListResponse, AppAssetListOutcome>(
            SdkPath.WithQuery(
                $"{AppPath(projectId, app)}/assets",
                ("version", version),
                ("prefix", prefix),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("cursor", cursor)),
            SdkWireJsonContext.Default.AppAssetListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<AppMetricsOutcome> GetMetricsAsync(
        string projectId,
        string app,
        string range = "1h",
        string? release = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppMetricsResponse, AppMetricsOutcome>(
            SdkPath.WithQuery(
                $"{AppPath(projectId, app)}/metrics",
                ("range", range),
                ("release", release)),
            SdkWireJsonContext.Default.AppMetricsResponse,
            static body => body,
            cancellationToken);

    public Task<AppAlertRuleOutcome> GetAlertsAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppAlertRuleResponse, AppAlertRuleOutcome>(
            $"{AppPath(projectId, app)}/alerts",
            SdkWireJsonContext.Default.AppAlertRuleResponse,
            static body => body,
            cancellationToken);

    public Task<AppAlertRuleOutcome> UpdateAlertsAsync(
        string projectId,
        string app,
        PutAppAlertRuleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PutAppAlertRuleRequest, AppAlertRuleResponse, AppAlertRuleOutcome>(
            HttpMethod.Put,
            $"{AppPath(projectId, app)}/alerts",
            request,
            SdkWireJsonContext.Default.PutAppAlertRuleRequest,
            SdkWireJsonContext.Default.AppAlertRuleResponse,
            static body => body,
            cancellationToken);
    }

    public Task<PurgeCacheOutcome> PurgeCacheAsync(
        string projectId,
        string app,
        PurgeCacheRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PurgeCacheRequest, PurgeCacheResponse, PurgeCacheOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/cache/purge",
            request,
            SdkWireJsonContext.Default.PurgeCacheRequest,
            SdkWireJsonContext.Default.PurgeCacheResponse,
            static body => body,
            cancellationToken);
    }
}
