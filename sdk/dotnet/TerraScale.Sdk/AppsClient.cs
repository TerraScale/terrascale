namespace TerraScale.Sdk;

public sealed class AppsClient
{
    private static readonly RollbackAppRequest EmptyRollback = new();

    private readonly SdkTransport _transport;

    internal AppsClient(SdkTransport transport) => _transport = transport;

    public Task<ListAppsOutcome> ListAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedAppList, ListAppsOutcome>(
            AppsPath(projectId),
            SdkWireJsonContext.Default.HostedAppList,
            static body => body,
            cancellationToken);

    public Task<GetAppOutcome> GetAsync(string projectId, string app, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedAppInfo, GetAppOutcome>(
            AppPath(projectId, app),
            SdkWireJsonContext.Default.HostedAppInfo,
            static body => body,
            cancellationToken);

    public Task<DeployAppOutcome> DeployAsync(
        string projectId,
        string app,
        DeployAppRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = $"{AppPath(projectId, app)}/deploy";
        if (SdkPath.Validate(path) is { } invalid)
        {
            return Task.FromResult<DeployAppOutcome>(invalid);
        }
        if (request.Component is not { Length: > 0 and <= DeployAppRequest.MaxComponentBytes })
        {
            return Task.FromResult<DeployAppOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Provide a nonempty Wasm component of at most 4 MiB."));
        }
        var packed = request.Compressed();
        if (packed.Component.Length > DeployAppRequest.MaxPackageBytes)
        {
            return Task.FromResult<DeployAppOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "The Wasm package must fit in 1 MiB after gzip compression."));
        }
        return _transport.SendBodyAsync<DeployAppRequest, HostedAppInfo, DeployAppOutcome>(
            HttpMethod.Post,
            path,
            packed,
            SdkWireJsonContext.Default.DeployAppRequest,
            SdkWireJsonContext.Default.HostedAppInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RollbackAppOutcome> RollbackAsync(
        string projectId,
        string app,
        RollbackAppRequest? request = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RollbackAppRequest, HostedAppInfo, RollbackAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/rollback",
            request ?? EmptyRollback,
            SdkWireJsonContext.Default.RollbackAppRequest,
            SdkWireJsonContext.Default.HostedAppInfo,
            static body => body,
            cancellationToken);

    public Task<InvokeAppOutcome> InvokeAsync(
        string projectId,
        string app,
        InvokeAppRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<InvokeAppRequest, InvokeAppResponse, InvokeAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/invoke",
            request,
            SdkWireJsonContext.Default.InvokeAppRequest,
            SdkWireJsonContext.Default.InvokeAppResponse,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteAppOutcome> DeleteAsync(string projectId, string app, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteAppOutcome>(
            AppPath(projectId, app),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    private static string AppsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/apps";

    private static string AppPath(string projectId, string app) => $"{AppsPath(projectId)}/{SdkPath.Segment(app)}";
}
