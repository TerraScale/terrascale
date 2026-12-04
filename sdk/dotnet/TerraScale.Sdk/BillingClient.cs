namespace TerraScale.Sdk;

public sealed class BillingClient
{
    private readonly SdkTransport _transport;

    internal BillingClient(SdkTransport transport) => _transport = transport;

    public Task<ListBillingPlansOutcome> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<BillingPlan>, ListBillingPlansOutcome>("billing/plans", static body => body.Items, cancellationToken);

    public Task<GetSubscriptionOutcome> GetSubscriptionAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<BillingSubscription, GetSubscriptionOutcome>("billing/subscription", static body => body, cancellationToken);

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CheckoutRequest, CheckoutSession, CreateCheckoutOutcome>(
            HttpMethod.Post,
            "billing/checkout",
            request,
            static body => body,
            cancellationToken);
    }

    public Task<CreateCheckoutOutcome> CreateCheckoutAsync(
        string planSlug,
        Uri successUrl,
        Uri cancelUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(successUrl);
        ArgumentNullException.ThrowIfNull(cancelUrl);
        return CreateCheckoutAsync(new CheckoutRequest(planSlug, successUrl.AbsoluteUri, cancelUrl.AbsoluteUri), cancellationToken);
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
            static body => body,
            cancellationToken);
    }

    public Task<CreateBillingPortalOutcome> CreatePortalSessionAsync(Uri returnUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(returnUrl);
        return CreatePortalSessionAsync(new BillingPortalRequest(returnUrl.AbsoluteUri), cancellationToken);
    }

    public Task<GetAccountUsageOutcome> GetAccountUsageAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AccountUsage, GetAccountUsageOutcome>("billing/usage", static body => body, cancellationToken);

    public Task<GetProjectUsageOutcome> GetProjectUsageAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectUsage, GetProjectUsageOutcome>(
            $"{ProjectsClient.ProjectPath(projectId)}/usage",
            static body => body,
            cancellationToken);
}
