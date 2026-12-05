using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Billing;

public sealed class BillingTabEndpoint(DashboardTabScopes scopes, DashboardOptions options, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/billing");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, BillingView.Key, scope => ValueTask.FromResult(BillingView.Fragment(scope, options, BillingView.CheckoutOf(HttpContext), timeProvider.GetUtcNow())), cancellationToken);
}

public sealed class BillingStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/billing");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, BillingView.Key, scope =>
        {
            var checkout = BillingView.CheckoutOf(HttpContext);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => BillingView.RenderAsync(writer, scope, options, checkout, trigger, timeProvider.GetUtcNow(), ct),
                BillingView.Relevant));
        }, cancellationToken);
}

public sealed class BillingCheckoutActionEndpoint(DashboardTabScopes scopes, DashboardOptions options) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/billing/checkout");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, BillingView.Key, scope => CheckoutAsync(scope, cancellationToken), cancellationToken);

    private async ValueTask<DatastarResponse> CheckoutAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var planSlug = form["planSlug"];
        if (planSlug.Length is 0 or > 64)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose a plan to upgrade to.", "Plan required");
        }

        var outcome = await scope.Client.Billing.CreateCheckoutAsync(
            planSlug,
            BillingView.BillingPageUri(HttpContext, options, scope.ProjectId, BillingView.CheckoutSuccess),
            BillingView.BillingPageUri(HttpContext, options, scope.ProjectId, BillingView.CheckoutCanceled),
            cancellationToken);
        return outcome switch
        {
            CheckoutSession session => BillingRedirects.To(session.Url, "Stripe checkout"),
            ApiFailure failure => Failed(failure),
        };
    }

    private static DatastarResponse Failed(ApiFailure failure)
    {
        var error = DashboardErrorMapper.Map(failure);
        return BillingView.IsNotConfigured(error)
            ? DashboardResponses.Toast(DashboardTones.Info, $"Stripe checkout is not available on this deployment yet. {error.Message}", "Checkout unavailable")
            : DashboardResponses.Toast(error.Tone, error.Message, error.Title);
    }
}

public sealed class BillingPortalActionEndpoint(DashboardTabScopes scopes, DashboardOptions options) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/billing/portal");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, BillingView.Key, scope => PortalAsync(scope, cancellationToken), cancellationToken);

    private async ValueTask<DatastarResponse> PortalAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var outcome = await scope.Client.Billing.CreatePortalSessionAsync(BillingView.BillingPageUri(HttpContext, options, scope.ProjectId, null), cancellationToken);
        return outcome switch
        {
            BillingPortalSession portal => BillingRedirects.To(portal.Url, "Stripe billing portal"),
            ApiFailure failure => Failed(failure),
        };
    }

    private static DatastarResponse Failed(ApiFailure failure)
    {
        var error = DashboardErrorMapper.Map(failure);
        return BillingView.IsNotConfigured(error)
            ? DashboardResponses.Toast(DashboardTones.Info, $"The Stripe billing portal is not available yet. {error.Message}", "Billing portal unavailable")
            : DashboardResponses.Toast(error.Tone, error.Message, error.Title);
    }
}

public static class BillingRedirects
{
    public static bool IsSafe(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    public static DatastarResponse To(string? url, string destination) =>
        IsSafe(url)
            ? DatastarResults.Redirect(url!)
            : DashboardResponses.Toast(DashboardTones.Danger, $"{destination} returned an unsafe redirect URL.", "Redirect blocked");
}
