namespace TerraScale.Sdk;

public sealed class AppsClient
{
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
        return _transport.SendBodyAsync<DeployAppRequest, HostedAppInfo, DeployAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/deploy",
            request.Compressed(),
            SdkWireJsonContext.Default.DeployAppRequest,
            SdkWireJsonContext.Default.HostedAppInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RollbackAppOutcome> RollbackAsync(
        string projectId,
        string app,
        RollbackAppRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<RollbackAppRequest, HostedAppInfo, RollbackAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/rollback",
            request,
            SdkWireJsonContext.Default.RollbackAppRequest,
            SdkWireJsonContext.Default.HostedAppInfo,
            static body => body,
            cancellationToken);
    }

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
