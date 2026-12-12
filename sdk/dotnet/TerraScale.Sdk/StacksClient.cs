namespace TerraScale.Sdk;

public sealed class StacksClient
{
    private readonly SdkTransport _transport;

    internal StacksClient(SdkTransport transport) => _transport = transport;

    public Task<ListStacksOutcome> ListAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<StackList, ListStacksOutcome>(
            StacksPath(projectId),
            SdkWireJsonContext.Default.StackList,
            static body => body,
            cancellationToken);

    public Task<GetStackOutcome> GetAsync(string projectId, string stack, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<StackInfo, GetStackOutcome>(
            StackPath(projectId, stack),
            SdkWireJsonContext.Default.StackInfo,
            static body => body,
            cancellationToken);

    public Task<DeployStackOutcome> DeployAsync(
        string projectId,
        string stack,
        DeployStackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<DeployStackRequest, StackInfo, DeployStackOutcome>(
            HttpMethod.Post,
            $"{StackPath(projectId, stack)}/deploy",
            request,
            SdkWireJsonContext.Default.DeployStackRequest,
            SdkWireJsonContext.Default.StackInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RollbackStackOutcome> RollbackAsync(
        string projectId,
        string stack,
        RollbackStackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<RollbackStackRequest, StackInfo, RollbackStackOutcome>(
            HttpMethod.Post,
            $"{StackPath(projectId, stack)}/rollback",
            request,
            SdkWireJsonContext.Default.RollbackStackRequest,
            SdkWireJsonContext.Default.StackInfo,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteStackOutcome> DeleteAsync(string projectId, string stack, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteStackOutcome>(
            StackPath(projectId, stack),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    private static string StacksPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/stacks";

    private static string StackPath(string projectId, string stack) => $"{StacksPath(projectId)}/{SdkPath.Segment(stack)}";
}
