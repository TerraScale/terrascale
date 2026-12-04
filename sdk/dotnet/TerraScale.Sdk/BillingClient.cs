namespace TerraScale.Sdk;

public readonly union ListBillingPlansOutcome(
    IReadOnlyList<BillingPlan>,
    Unauthorized,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListBillingPlansOutcome>
{
    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "unauthorized" => new Unauthorized(error.Message),
        _ => error.Unexpected(),
    };

    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetSubscriptionOutcome(
    BillingSubscription,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetSubscriptionOutcome>
{
    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateCheckoutOutcome(
    CheckoutSession,
    ValidationFailed,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateCheckoutOutcome>
{
    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateBillingPortalOutcome(
    BillingPortalSession,
    ValidationFailed,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateBillingPortalOutcome>
{
    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetProjectUsageOutcome(
    ProjectUsage,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetProjectUsageOutcome>
{
    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class BillingClient
{
    private readonly SdkTransport _transport;

    internal BillingClient(SdkTransport transport) => _transport = transport;

    public Task<ListBillingPlansOutcome> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<BillingPlanList, ListBillingPlansOutcome>(
            HttpMethod.Get,
            "billing/plans",
            null,
            SdkJsonContext.Default.BillingPlanList,
            static body => body.Items,
            cancellationToken);

    public Task<GetSubscriptionOutcome> GetSubscriptionAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<BillingSubscription, GetSubscriptionOutcome>(
            HttpMethod.Get,
            "billing/subscription",
            null,
            SdkJsonContext.Default.BillingSubscription,
            static body => body,
            cancellationToken);

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(
        CheckoutRequest request,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<CheckoutSession, CreateCheckoutOutcome>(
            HttpMethod.Post,
            "billing/checkout",
            SdkTransport.Json(request, SdkJsonContext.Default.CheckoutRequest),
            SdkJsonContext.Default.CheckoutSession,
            static body => body,
            cancellationToken);

    public Task<CreateBillingPortalOutcome> CreatePortalSessionAsync(
        BillingPortalRequest request,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<BillingPortalSession, CreateBillingPortalOutcome>(
            HttpMethod.Post,
            "billing/portal",
            SdkTransport.Json(request, SdkJsonContext.Default.BillingPortalRequest),
            SdkJsonContext.Default.BillingPortalSession,
            static body => body,
            cancellationToken);

    public Task<GetProjectUsageOutcome> GetProjectUsageAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ProjectUsage, GetProjectUsageOutcome>(
            HttpMethod.Get,
            $"projects/{SdkPath.Segment(projectId)}/usage",
            null,
            SdkJsonContext.Default.ProjectUsage,
            static body => body,
            cancellationToken);
}
