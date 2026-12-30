namespace TerraScale;

public sealed partial class AppsClient
{
    public Task<AppPreviewListOutcome> ListPreviewsAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedPreviewList, AppPreviewListOutcome>(
            $"{AppPath(projectId, app)}/previews",
            SdkWireJsonContext.Default.HostedPreviewList,
            static body => body,
            cancellationToken);

    public Task<AppPreviewOutcome> CreatePreviewAsync(
        string projectId,
        string app,
        CreateAppPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateAppPreviewRequest, HostedPreviewInfo, AppPreviewOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/previews",
            request,
            SdkWireJsonContext.Default.CreateAppPreviewRequest,
            SdkWireJsonContext.Default.HostedPreviewInfo,
            static body => body,
            cancellationToken);
    }

    public Task<AppPreviewOutcome> GetPreviewAsync(
        string projectId,
        string app,
        string version,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedPreviewInfo, AppPreviewOutcome>(
            $"{AppPath(projectId, app)}/previews/{SdkPath.Segment(version)}",
            SdkWireJsonContext.Default.HostedPreviewInfo,
            static body => body,
            cancellationToken);

    public Task<RolloutAppOutcome> PromotePreviewAsync(
        string projectId,
        string app,
        string version,
        PromoteAppPreviewRequest? request = null,
        CancellationToken cancellationToken = default) =>
        request is null
            ? _transport.PostEmptyAsync<HostedRolloutAppInfo, RolloutAppOutcome>(
                $"{AppPath(projectId, app)}/previews/{SdkPath.Segment(version)}/promote",
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken)
            : _transport.SendBodyAsync<PromoteAppPreviewRequest, HostedRolloutAppInfo, RolloutAppOutcome>(
                HttpMethod.Post,
                $"{AppPath(projectId, app)}/previews/{SdkPath.Segment(version)}/promote",
                request,
                SdkWireJsonContext.Default.PromoteAppPreviewRequest,
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken);

    public Task<DeleteAppPreviewOutcome> DeletePreviewAsync(
        string projectId,
        string app,
        string version,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedAppPreviewResponse, DeleteAppPreviewOutcome>(
            $"{AppPath(projectId, app)}/previews/{SdkPath.Segment(version)}",
            SdkWireJsonContext.Default.DeletedAppPreviewResponse,
            static body => body,
            cancellationToken);

    public Task<AppRolloutStatusOutcome> GetRolloutAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedAppRolloutStatus, AppRolloutStatusOutcome>(
            $"{AppPath(projectId, app)}/rollout",
            SdkWireJsonContext.Default.HostedAppRolloutStatus,
            static body => body,
            cancellationToken);

    public Task<AppRolloutStatusOutcome> StartRolloutAsync(
        string projectId,
        string app,
        StartAppRolloutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<StartAppRolloutRequest, HostedAppRolloutStatus, AppRolloutStatusOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/rollout",
            request,
            SdkWireJsonContext.Default.StartAppRolloutRequest,
            SdkWireJsonContext.Default.HostedAppRolloutStatus,
            static body => body,
            cancellationToken);
    }

    public Task<AppRolloutStatusOutcome> UpdateRolloutAsync(
        string projectId,
        string app,
        UpdateAppRolloutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateAppRolloutRequest, HostedAppRolloutStatus, AppRolloutStatusOutcome>(
            HttpMethod.Patch,
            $"{AppPath(projectId, app)}/rollout",
            request,
            SdkWireJsonContext.Default.UpdateAppRolloutRequest,
            SdkWireJsonContext.Default.HostedAppRolloutStatus,
            static body => body,
            cancellationToken);
    }

    public Task<RolloutAppOutcome> FinishRolloutAsync(
        string projectId,
        string app,
        FinishAppRolloutRequest? request = null,
        CancellationToken cancellationToken = default) =>
        request is null
            ? _transport.PostEmptyAsync<HostedRolloutAppInfo, RolloutAppOutcome>(
                $"{AppPath(projectId, app)}/rollout/finish",
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken)
            : _transport.SendBodyAsync<FinishAppRolloutRequest, HostedRolloutAppInfo, RolloutAppOutcome>(
                HttpMethod.Post,
                $"{AppPath(projectId, app)}/rollout/finish",
                request,
                SdkWireJsonContext.Default.FinishAppRolloutRequest,
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken);

    public Task<RolloutAppOutcome> AbortRolloutAsync(
        string projectId,
        string app,
        AbortAppRolloutRequest? request = null,
        CancellationToken cancellationToken = default) =>
        request is null
            ? _transport.PostEmptyAsync<HostedRolloutAppInfo, RolloutAppOutcome>(
                $"{AppPath(projectId, app)}/rollout/abort",
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken)
            : _transport.SendBodyAsync<AbortAppRolloutRequest, HostedRolloutAppInfo, RolloutAppOutcome>(
                HttpMethod.Post,
                $"{AppPath(projectId, app)}/rollout/abort",
                request,
                SdkWireJsonContext.Default.AbortAppRolloutRequest,
                SdkWireJsonContext.Default.HostedRolloutAppInfo,
                static body => body,
                cancellationToken);

    public Task<AutoRollbackStatusOutcome> GetAutoRollbackAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedAutoRollbackStatus, AutoRollbackStatusOutcome>(
            $"{AppPath(projectId, app)}/auto-rollback",
            SdkWireJsonContext.Default.HostedAutoRollbackStatus,
            static body => body,
            cancellationToken);

    public Task<AutoRollbackStatusOutcome> SetAutoRollbackAsync(
        string projectId,
        string app,
        ArmAutoRollbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<ArmAutoRollbackRequest, HostedAutoRollbackStatus, AutoRollbackStatusOutcome>(
            HttpMethod.Put,
            $"{AppPath(projectId, app)}/auto-rollback",
            request,
            SdkWireJsonContext.Default.ArmAutoRollbackRequest,
            SdkWireJsonContext.Default.HostedAutoRollbackStatus,
            static body => body,
            cancellationToken);
    }

    public Task<AutoRollbackStatusOutcome> DisableAutoRollbackAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<HostedAutoRollbackStatus, AutoRollbackStatusOutcome>(
            $"{AppPath(projectId, app)}/auto-rollback",
            SdkWireJsonContext.Default.HostedAutoRollbackStatus,
            static body => body,
            cancellationToken);
}
