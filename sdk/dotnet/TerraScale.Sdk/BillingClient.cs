namespace TerraScale.Sdk;

public sealed class BillingClient
{
    private readonly SdkTransport _transport;

    internal BillingClient(SdkTransport transport) => _transport = transport;

    public Task<ListBillingPlansOutcome> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<BillingPlan>, ListBillingPlansOutcome>("billing/plans", SdkWireJsonContext.Default.ItemsResponseBillingPlan, static body => body.Items, cancellationToken);

    public Task<ListPaymentProvidersOutcome> ListProvidersAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<PaymentProviderInfo>, ListPaymentProvidersOutcome>("billing/providers", SdkWireJsonContext.Default.ItemsResponsePaymentProviderInfo, static body => body.Items, cancellationToken);

    public Task<GetSubscriptionOutcome> GetSubscriptionAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<BillingSubscription, GetSubscriptionOutcome>("billing/subscription", SdkWireJsonContext.Default.BillingSubscription, static body => body, cancellationToken);

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CheckoutRequest, CheckoutSession, CreateCheckoutOutcome>(
            HttpMethod.Post,
            "billing/checkout",
            request,
            SdkWireJsonContext.Default.CheckoutRequest,
            SdkWireJsonContext.Default.CheckoutSession,
            static body => body,
            cancellationToken);
    }

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(
        string planSlug,
        Uri successUrl,
        Uri cancelUrl,
        CancellationToken cancellationToken = default) =>
        CreateCheckoutAsync(planSlug, successUrl, cancelUrl, null, cancellationToken);

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(
        string planSlug,
        Uri successUrl,
        Uri cancelUrl,
        string? provider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(successUrl);
        ArgumentNullException.ThrowIfNull(cancelUrl);
        return CreateCheckoutAsync(new CheckoutRequest(planSlug, successUrl.AbsoluteUri, cancelUrl.AbsoluteUri, provider), cancellationToken);
    }

    public Task<CreateBillingPortalOutcome> CreatePortalSessionAsync(
        BillingPortalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<BillingPortalRequest, BillingPortalSession, CreateBillingPortalOutcome>(
            HttpMethod.Post,
            "billing/portal",
            request,
            SdkWireJsonContext.Default.BillingPortalRequest,
            SdkWireJsonContext.Default.BillingPortalSession,
            static body => body,
            cancellationToken);
    }

    public Task<CreateBillingPortalOutcome> CreatePortalSessionAsync(Uri returnUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(returnUrl);
        return CreatePortalSessionAsync(new BillingPortalRequest(returnUrl.AbsoluteUri), cancellationToken);
    }

    public Task<SetRequestBudgetOutcome> SetRequestBudgetAsync(SetRequestBudget request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SetRequestBudget, RequestBudget, SetRequestBudgetOutcome>(
            HttpMethod.Post,
            "billing/request-budget",
            request,
            SdkWireJsonContext.Default.SetRequestBudget,
            SdkWireJsonContext.Default.RequestBudget,
            static body => body,
            cancellationToken);
    }

    public Task<SetStorageBudgetOutcome> SetStorageBudgetAsync(SetStorageBudget request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SetStorageBudget, StorageBudget, SetStorageBudgetOutcome>(
            HttpMethod.Post,
            "billing/storage-budget",
            request,
            SdkWireJsonContext.Default.SetStorageBudget,
            SdkWireJsonContext.Default.StorageBudget,
            static body => body,
            cancellationToken);
    }

    public Task<GetAccountUsageOutcome> GetAccountUsageAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AccountUsage, GetAccountUsageOutcome>("billing/usage", SdkWireJsonContext.Default.AccountUsage, static body => body, cancellationToken);

    public Task<GetProjectUsageOutcome> GetProjectUsageAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectUsage, GetProjectUsageOutcome>(
            "usage",
            SdkWireJsonContext.Default.ProjectUsage,
            static body => body,
            cancellationToken);

    public Task<GetProjectUsageOutcome> GetProjectUsageAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectUsage, GetProjectUsageOutcome>(
            $"{ProjectsClient.ProjectPath(projectId)}/usage",
            SdkWireJsonContext.Default.ProjectUsage,
            static body => body,
            cancellationToken);

    public Task<ListProjectPlanOverridesOutcome> ListProjectPlanOverridesAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ProjectPlanOverrideInfo>, ListProjectPlanOverridesOutcome>(
            "billing/project-plans",
            SdkWireJsonContext.Default.ItemsResponseProjectPlanOverrideInfo,
            static body => body.Items,
            cancellationToken);

    public Task<GetProjectPlanOverrideOutcome> GetProjectPlanOverrideAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectPlanOverrideInfo, GetProjectPlanOverrideOutcome>(
            $"billing/project-plans/{SdkPath.Segment(projectId)}",
            SdkWireJsonContext.Default.ProjectPlanOverrideInfo,
            static body => body,
            cancellationToken);

    public Task<SetProjectPlanOverrideOutcome> SetProjectPlanOverrideAsync(
        string projectId,
        SetProjectPlanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SetProjectPlanRequest, ProjectPlanOverrideInfo, SetProjectPlanOverrideOutcome>(
            HttpMethod.Put,
            $"billing/project-plans/{SdkPath.Segment(projectId)}",
            request,
            SdkWireJsonContext.Default.SetProjectPlanRequest,
            SdkWireJsonContext.Default.ProjectPlanOverrideInfo,
            static body => body,
            cancellationToken);
    }

    public Task<ClearProjectPlanOverrideOutcome> ClearProjectPlanOverrideAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        _transport.SendRawJsonAsync<ClearProjectPlanOverrideOutcome>(
            HttpMethod.Delete,
            $"billing/project-plans/{SdkPath.Segment(projectId)}",
            null,
            static (_, response) =>
                response.StatusCode == System.Net.HttpStatusCode.NoContent
                    ? new ProjectPlanCleared()
                    : (ApiFailure)new UnexpectedResponse(
                        (int)response.StatusCode,
                        "unexpected_status",
                        "Expected HTTP 204 when removing a project plan override.",
                        SdkTransport.RequestIdOf(response)),
            cancellationToken);
}
