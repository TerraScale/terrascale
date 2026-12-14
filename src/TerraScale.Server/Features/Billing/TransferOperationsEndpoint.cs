using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Billing;

public sealed record OperationTransfer(string Owner, string Project, string Scope, long Limit, long Received, long Needed);

public sealed class TransferOperationsEndpoint(PeerAuth auth, PeerDiscovery discovery, BillingStore billing)
    : Endpoint<OperationTransfer, IResult>
{
    internal const string Path = "internal/billing/transfer";

    public override void Configure()
    {
        Post("/" + Path);
        AuthenticateInHandler();
        Tags("Billing");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<long>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(OperationTransfer request, CancellationToken cancellationToken) =>
        auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await TransferAsync(request, cancellationToken),
        };

    private async ValueTask<IResult> TransferAsync(OperationTransfer request, CancellationToken ct)
    {
        var peer = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (discovery.Find(peer) is null || !Identifiers.IsValidDocumentId(request.Owner)
            || !Identifiers.IsValidDocumentId(request.Project) || request.Received < 0 || request.Needed <= 0)
        {
            return Results.BadRequest();
        }

        var quota = await billing.CheckMonthlyRequestQuotaAsync(request.Owner, request.Project, ct);
        return quota switch
        {
            QuotaAvailable { Operations: { } allowance } when allowance.Grant(peer, request) is { } total => Results.Ok(total),
            PlanLimitExceeded => Results.Ok(request.Received),
            QuotaAvailable or BillingStorageError => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }
}
