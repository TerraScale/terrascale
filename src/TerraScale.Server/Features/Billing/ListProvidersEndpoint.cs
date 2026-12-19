using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class ListProvidersEndpoint(PlatformPaymentProviders providers) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/providers");
        AllowAnonymous();
        Tags("Billing");
        Summary("List payment providers");
        Description("Lists configured self-service payment providers, their currencies, plan availability, Pix support, and portal capabilities. No authentication.");
        Produces<PaymentProviderListResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(Results.Json(new PaymentProviderListResponse(providers.ListProviders()), ServerJson.Options));
}
