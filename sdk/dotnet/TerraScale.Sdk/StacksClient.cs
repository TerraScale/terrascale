namespace TerraScale.Sdk;

public sealed class StacksClient
{
    private static readonly RollbackStackRequest EmptyRollback = new();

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
        DeployStackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Spec is null)
        {
            return Task.FromResult<DeployStackOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Provide a stack spec."));
        }
        return DeployAsync(projectId, request.Spec.Name, request, cancellationToken);
    }

    public Task<DeployStackOutcome> DeployAsync(
        string projectId,
        string stack,
        DeployStackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = $"{StackPath(projectId, stack)}/deploy";
        if (SdkPath.Validate(path) is { } invalid)
        {
            return Task.FromResult<DeployStackOutcome>(invalid);
        }
        if (request.Spec is null)
        {
            return Task.FromResult<DeployStackOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Provide a stack spec."));
        }
        if (!string.Equals(request.Spec.Name, stack, StringComparison.Ordinal))
        {
            return Task.FromResult<DeployStackOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "The stack name must match spec.name."));
        }
        return _transport.SendBodyAsync<DeployStackRequest, StackInfo, DeployStackOutcome>(
            HttpMethod.Post,
            path,
            request,
            SdkWireJsonContext.Default.DeployStackRequest,
            SdkWireJsonContext.Default.StackInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RollbackStackOutcome> RollbackAsync(
        string projectId,
        string stack,
        RollbackStackRequest? request = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RollbackStackRequest, StackInfo, RollbackStackOutcome>(
            HttpMethod.Post,
            $"{StackPath(projectId, stack)}/rollback",
            request ?? EmptyRollback,
            SdkWireJsonContext.Default.RollbackStackRequest,
            SdkWireJsonContext.Default.StackInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteStackOutcome> DeleteAsync(string projectId, string stack, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteStackOutcome>(
            StackPath(projectId, stack),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    private static string StacksPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/stacks";

    private static string StackPath(string projectId, string stack) => $"{StacksPath(projectId)}/{SdkPath.Segment(stack)}";
}
