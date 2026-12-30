using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale;

public sealed partial class AppsClient
{
    private readonly SdkTransport _transport;

    internal AppsClient(SdkTransport transport) => _transport = transport;

    public Task<ListAppsOutcome> ListAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedReleaseAppList, ListAppsOutcome>(
            AppsPath(projectId),
            SdkWireJsonContext.Default.HostedReleaseAppList,
            static body => body,
            cancellationToken);

    public Task<GetAppOutcome> GetAsync(string projectId, string app, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HostedReleaseAppInfo, GetAppOutcome>(
            AppPath(projectId, app),
            SdkWireJsonContext.Default.HostedReleaseAppInfo,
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
        return _transport.SendBodyAsync<RollbackAppRequest, HostedReleaseAppInfo, RollbackAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/rollback",
            request,
            SdkWireJsonContext.Default.RollbackAppRequest,
            SdkWireJsonContext.Default.HostedReleaseAppInfo,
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

    public Task<InvokeHostedAppOutcome> InvokeAsync(
        string projectId,
        string app,
        InvokeHostedAppRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<InvokeHostedAppRequest, InvokeHostedAppResponse, InvokeHostedAppOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/invoke",
            request,
            SdkWireJsonContext.Default.InvokeHostedAppRequest,
            SdkWireJsonContext.Default.InvokeHostedAppResponse,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteAppOutcome> DeleteAsync(string projectId, string app, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedAppResponse, DeleteAppOutcome>(
            AppPath(projectId, app),
            SdkWireJsonContext.Default.DeletedAppResponse,
            static body => body,
            cancellationToken);

    public Task<AppDomainListOutcome> ListDomainsAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppDomainList, AppDomainListOutcome>(
            DomainsPath(projectId),
            SdkWireJsonContext.Default.AppDomainList,
            static body => body,
            cancellationToken);

    public Task<AppDomainOutcome> AddDomainAsync(
        string projectId,
        string host,
        string path,
        string app,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        return _transport.SendBodyAsync<AddAppDomainRequest, AppDomainInfo, AppDomainOutcome>(
            HttpMethod.Post,
            DomainsPath(projectId),
            new AddAppDomainRequest(host, path, app, tenantId),
            SdkWireJsonContext.Default.AddAppDomainRequest,
            SdkWireJsonContext.Default.AppDomainInfo,
            static body => body,
            cancellationToken);
    }

    public Task<AppDomainOutcome> UpdateDomainAsync(
        string projectId,
        string id,
        string? tenantId,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateAppDomainRequest, AppDomainInfo, AppDomainOutcome>(
            HttpMethod.Patch,
            DomainPath(projectId, id),
            new UpdateAppDomainRequest(tenantId),
            SdkWireJsonContext.Default.UpdateAppDomainRequest,
            SdkWireJsonContext.Default.AppDomainInfo,
            static body => body,
            cancellationToken);

    public Task<AppDomainOutcome> VerifyDomainAsync(string projectId, string id, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<AppDomainInfo, AppDomainOutcome>(
            $"{DomainPath(projectId, id)}/verify",
            SdkWireJsonContext.Default.AppDomainInfo,
            static body => body,
            cancellationToken);

    public Task<DeletedAppDomainOutcome> DeleteDomainAsync(string projectId, string id, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedAppDomainResponse, DeletedAppDomainOutcome>(
            DomainPath(projectId, id),
            SdkWireJsonContext.Default.DeletedAppDomainResponse,
            static body => body,
            cancellationToken);

    public Task<AppManagementOutcome> ListContainersAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<JsonElement, AppManagementOutcome>(
            ContainersPath(projectId),
            SdkWireJsonContext.Default.JsonElement,
            static body => body,
            cancellationToken);

    public Task<AppManagementOutcome> DeployContainerAsync(
        string projectId,
        string service,
        string image,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        return _transport.SendJsonAsync<JsonElement, AppManagementOutcome>(
            HttpMethod.Post,
            $"{ContainersPath(projectId)}/{SdkPath.Segment(service)}/deploy",
            SdkTransport.Json(new DeployContainerRequest(image, expectedVersion), SdkWireJsonContext.Default.DeployContainerRequest),
            ReleaseHeaders(FormattableString.Invariant($"deploy/{projectId}/{service}/{expectedVersion}/{image}")),
            SdkWireJsonContext.Default.JsonElement,
            static body => body,
            cancellationToken);
    }

    public Task<AppManagementOutcome> GetContainerAsync(string projectId, string service, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<JsonElement, AppManagementOutcome>(
            $"{ContainersPath(projectId)}/{SdkPath.Segment(service)}",
            SdkWireJsonContext.Default.JsonElement,
            static body => body,
            cancellationToken);

    public Task<AppManagementOutcome> RollbackContainerAsync(
        string projectId,
        string service,
        long expectedVersion,
        long? toVersion = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<JsonElement, AppManagementOutcome>(
            HttpMethod.Post,
            $"{ContainersPath(projectId)}/{SdkPath.Segment(service)}/rollback",
            SdkTransport.Json(new RollbackContainerRequest(expectedVersion, toVersion), SdkWireJsonContext.Default.RollbackContainerRequest),
            ReleaseHeaders(FormattableString.Invariant($"rollback/{projectId}/{service}/{expectedVersion}/{toVersion}")),
            SdkWireJsonContext.Default.JsonElement,
            static body => body,
            cancellationToken);

    public Task<AppManagementOutcome> GetContainerUsageAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<JsonElement, AppManagementOutcome>(
            $"{ContainersPath(projectId)}/usage",
            SdkWireJsonContext.Default.JsonElement,
            static body => body,
            cancellationToken);

    private static string AppsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/apps";

    private static string AppPath(string projectId, string app) => $"{AppsPath(projectId)}/{SdkPath.Segment(app)}";

    private static string DomainsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/app-domains";

    private static string DomainPath(string projectId, string id) => $"{DomainsPath(projectId)}/{SdkPath.Segment(id)}";

    private static KeyValuePair<string, string>[] ReleaseHeaders(string operation) =>
        [new("Idempotency-Key", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation))))];

    private static string ContainersPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/containers";
}
