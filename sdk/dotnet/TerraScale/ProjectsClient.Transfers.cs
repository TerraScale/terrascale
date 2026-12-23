namespace TerraScale;

public sealed partial class ProjectsClient
{
    private const string TransfersPath = "ownership-transfers";

    public Task<ProjectTransferOutcome> StartTransferAsync(StartProjectTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<StartProjectTransferRequest, ProjectTransferInfo, ProjectTransferOutcome>(
            HttpMethod.Post,
            TransfersPath,
            request,
            SdkWireJsonContext.Default.StartProjectTransferRequest,
            SdkWireJsonContext.Default.ProjectTransferInfo,
            static body => body,
            cancellationToken);
    }

    public Task<ListProjectTransfersOutcome> ListTransfersAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectTransferList, ListProjectTransfersOutcome>(
            TransfersPath,
            SdkWireJsonContext.Default.ProjectTransferList,
            static body => body,
            cancellationToken);

    public Task<ProjectTransferOutcome> GetTransferAsync(string transferId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectTransferInfo, ProjectTransferOutcome>(
            TransferPath(transferId),
            SdkWireJsonContext.Default.ProjectTransferInfo,
            static body => body,
            cancellationToken);

    public Task<ReviewProjectTransferOutcome> ReviewTransferAsync(string transferId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectTransferReview, ReviewProjectTransferOutcome>(
            $"{TransferPath(transferId)}/review",
            SdkWireJsonContext.Default.ProjectTransferReview,
            static body => body,
            cancellationToken);

    public Task<ProjectTransferOutcome> AcceptTransferAsync(string transferId, AcceptProjectTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<AcceptProjectTransferRequest, ProjectTransferInfo, ProjectTransferOutcome>(
            HttpMethod.Post,
            $"{TransferPath(transferId)}/accept",
            request,
            SdkWireJsonContext.Default.AcceptProjectTransferRequest,
            SdkWireJsonContext.Default.ProjectTransferInfo,
            static body => body,
            cancellationToken);
    }

    public Task<EndProjectTransferOutcome> DeclineTransferAsync(string transferId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<ProjectTransferEnded, EndProjectTransferOutcome>(
            $"{TransferPath(transferId)}/decline",
            SdkWireJsonContext.Default.ProjectTransferEnded,
            static body => body,
            cancellationToken);

    public Task<EndProjectTransferOutcome> CancelTransferAsync(string transferId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<ProjectTransferEnded, EndProjectTransferOutcome>(
            $"{TransferPath(transferId)}/cancel",
            SdkWireJsonContext.Default.ProjectTransferEnded,
            static body => body,
            cancellationToken);

    public Task<EndProjectTransferOutcome> CancelTransferByLinkAsync(string token, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ProjectTransferTokenRequest, ProjectTransferEnded, EndProjectTransferOutcome>(
            HttpMethod.Post,
            $"{TransfersPath}/cancel-link",
            new ProjectTransferTokenRequest(token),
            SdkWireJsonContext.Default.ProjectTransferTokenRequest,
            SdkWireJsonContext.Default.ProjectTransferEnded,
            static body => body,
            cancellationToken);

    public Task<TransferBlockOutcome> BlockTransfersByLinkAsync(string token, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ProjectTransferTokenRequest, TransferBlockState, TransferBlockOutcome>(
            HttpMethod.Post,
            $"{TransfersPath}/block-link",
            new ProjectTransferTokenRequest(token),
            SdkWireJsonContext.Default.ProjectTransferTokenRequest,
            SdkWireJsonContext.Default.TransferBlockState,
            static body => body,
            cancellationToken);

    public Task<TransferBlockOutcome> UnblockTransfersAsync(CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<TransferBlockState, TransferBlockOutcome>(
            $"{TransfersPath}/block",
            SdkWireJsonContext.Default.TransferBlockState,
            static body => body,
            cancellationToken);

    public Task<InheritedAccessOutcome> ListInheritedAccessAsync(string transferId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<InheritedAccessInfo, InheritedAccessOutcome>(
            $"{TransferPath(transferId)}/inherited-access",
            SdkWireJsonContext.Default.InheritedAccessInfo,
            static body => body,
            cancellationToken);

    public Task<InheritedAccessOutcome> ReviewInheritedAccessAsync(string transferId, ReviewInheritedAccessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<ReviewInheritedAccessRequest, InheritedAccessInfo, InheritedAccessOutcome>(
            HttpMethod.Post,
            $"{TransferPath(transferId)}/inherited-access",
            request,
            SdkWireJsonContext.Default.ReviewInheritedAccessRequest,
            SdkWireJsonContext.Default.InheritedAccessInfo,
            static body => body,
            cancellationToken);
    }

    private static string TransferPath(string transferId) => $"{TransfersPath}/{SdkPath.Segment(transferId)}";
}
